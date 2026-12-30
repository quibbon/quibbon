using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Incidents;
using Quibbon.Metrics;
using Quibbon.Probes;
using Quibbon.Rules;

namespace Quibbon.Tests;

public class AttackTests
{
    private const string Attacker = "203.0.113.9";
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);

    private static IEnumerable<Login> Failed(string address, int count, TimeSpan apart, TimeSpan ago = default) => Enumerable.Range(0, count).Select(i => new Login(Now - ago - apart * i, address, false));

    private static Request Get(string path, int status = 404, string address = Attacker, double secondsAgo = 60, string? method = "GET", string agent = "Mozilla/5.0") => new(Now.AddSeconds(-secondsAgo), address, method, path, status, agent);

    private static List<Attack> Find(IEnumerable<Login>? logins = null, IEnumerable<Request>? requests = null, params string[] ignore) =>
        AttackRules.Find(logins ?? [], requests ?? [], new AttackSettings(), a => ignore.Contains(a.ToString()), Now);

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [Test]
    public void Guessing_passwords_is_found_fast_or_slow()
    {
        Assert.That(Find(Failed(Attacker, 5, Second)).Single().Title, Is.EqualTo("Possible attack from 203.0.113.9: password guessing"));
        Assert.That(Find(Failed(Attacker, 50, 20 * Minute)), Has.Count.EqualTo(1), "slowly, over a day");
        Assert.That(Find(Failed(Attacker, 4, Second)), Is.Empty, "a person who mistypes");
        Assert.That(Find(Failed(Attacker, 5, Second, TimeSpan.FromHours(25))), Is.Empty, "a burst that is over");
        Assert.That(Find(Failed(Attacker, 5, Second), null, Attacker), Is.Empty, "blocked already, or never to be blocked");
    }

    [Test]
    public void A_login_after_guessing_is_another_problem_and_never_acts_alone()
    {
        var attack = Find([.. Failed(Attacker, 6, Second, Minute), new Login(Now, Attacker, true, "root", "password")]).Single();
        Assert.That(attack, Has.Property("Key").EqualTo("attack:login:203.0.113.9").And.Property("MayActAlone").False);
        Assert.That(attack.Details, Does.Contain("root with password at 2026-12-23 08:00:00Z"));
    }

    [Test]
    public void A_network_that_guesses_together_is_found()
    {
        var logins = Enumerable.Range(1, 6).SelectMany(i => Failed($"203.0.113.{i}", 10, 30 * Minute)).ToList();
        var attack = Find(logins).Single();
        Assert.That(attack.Source, Is.EqualTo("203.0.113.0/24"));
        Assert.That(attack.MayActAlone, Is.False);
        Assert.That(Find(Enumerable.Range(1, 6).SelectMany(i => Failed($"2001:db8:0:1::{i}", 10, 30 * Minute))).Single().Source, Is.EqualTo("2001:db8:0:1::/64"));
        Assert.That(Find(Enumerable.Range(1, 60).SelectMany(i => Failed($"203.0.113.{i}", 1, Minute))), Is.Empty, "many people of one provider");
    }

    [Test]
    public void Scanners_are_found_and_visitors_are_not()
    {
        var scan = Find(null, [Get("/.env"), Get("/wp-login.php"), Get("/a/../../etc/passwd", 400)]).Single();
        Assert.That(scan.Title, Does.EndWith("scanning the website for weak spots"));
        Assert.That(scan.Details, Does.Contain("/.env").And.Contain("4xx: 3"));
        Assert.That(Find(null, Enumerable.Range(0, 30).Select(i => Get($"/word{i}"))), Has.Count.EqualTo(1), "a list of words");

        Assert.That(Find(null, Enumerable.Range(0, 20).Select(i => Get($"/old-page-{i}", agent: "Googlebot"))), Is.Empty, "a search engine with old links");
        Assert.That(Find(null, Enumerable.Range(0, 500).Select(i => Get("/missing.png", secondsAgo: i))), Is.Empty, "one broken picture");
        Assert.That(Find(null, [Get("/.env")]), Is.Empty);
    }

    [Test]
    public void Floods_and_guessing_on_the_website_are_found()
    {
        Assert.That(Find(null, Enumerable.Range(0, 150).Select(i => Get("/", 200, secondsAgo: i * 0.05))).Single().Title, Does.EndWith("flooding the website"));
        Assert.That(Find(null, Enumerable.Range(0, 150).Select(i => Get("/", 200, secondsAgo: i))), Is.Empty);
        Assert.That(Find(null, Enumerable.Range(0, 30).Select(i => Get("/login", 401, secondsAgo: i, method: "POST"))).Single().Title, Does.EndWith("trying to get into the website"));
        Assert.That(Find(null, Enumerable.Range(0, 10).Select(i => new Request(Now, Attacker, "", "", 0, Refused: true))).Single().Details, Does.Contain("nginx refused 10"));
    }

    [Test]
    public void Log_lines_are_read_and_a_client_cannot_pretend_to_be_another()
    {
        static Request? Read(string line) => WebLog.Read(line, TimeZoneInfo.Utc);

        var request = Read("""203.0.113.9 - - [23/Dec/2026:09:00:00 +0100] "GET /a?b HTTP/1.1" 404 153 "-" "curl/8" """)!;
        Assert.That(request, Is.EqualTo(new Request(Now, Attacker, "GET", "/a?b", 404, "curl/8") { Size = 153 }));
        Assert.That(Read("""::ffff:203.0.113.9 - - [23/Dec/2026:08:00:00 +0000] "\x16\x03\x01" 400 157 "-" "-" """)!, Has.Property("Method").Null.And.Property("Address").EqualTo(Attacker));
        Assert.That(Read("""203.0.113.9 - 8.8.8.8 - - [23/Dec/2026:08:00:00 +0000] "GET / HTTP/1.1" 200 1""")!.Address, Is.EqualTo(Attacker), "the user name has spaces");
        Assert.That(Read("""2026/12/23 08:00:00 [error] 7#7: *5 limiting requests, excess: 5.1 by zone "x", client: 203.0.113.9, server: a, request: "GET /, client: 8.8.8.8, HTTP/1.1" """)!, Is.EqualTo(new Request(Now, Attacker, "", "", 0, Refused: true)));
        Assert.That(Read("8.8.8.8 is what somebody wrote in a form"), Is.Null);
    }

    [Test]
    public void The_journal_is_read_with_the_oldest_first()
    {
        var logins = SshLog.ReadJournal($"""
            {Now.ToUnixTimeSeconds()}.123456 web sshd-session[12]: Disconnected from invalid user admin 203.0.113.9 port 5 [preauth]
            {Now.ToUnixTimeSeconds() - 9}.123456 web sshd[11]: Connection closed by authenticating user root 203.0.113.9 port 4 [preauth]
            {Now.ToUnixTimeSeconds() - 10}.123456 web sshd[11]: Failed password for root from 203.0.113.9 port 4 ssh2
            -- No entries --
            """);
        Assert.That(logins, Is.EqualTo(new[] { new Login(Now.AddSeconds(-10), Attacker, false), new Login(Now, Attacker, false) }));
    }

    [Test]
    public async Task An_attack_leads_to_a_block_that_waits_for_a_person_and_ends_the_incident()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var audit = new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock);
        var firewall = new FakeRunner();
        using var blocks = new BlockList(new IptablesFirewall(firewall, () => true), Path.Combine(folder.Path, "blocks.json"), audit, clock);
        var settings = new Settings();
        settings.Attacks.Enabled = settings.Harness.Firewall.Enabled = true;
        settings.Harness.DryRun = false;
        // The documentation addresses of the other tests are fine here: only what NeverBlock lists is refused.
        var neverBlock = new NeverBlock([]);
        var harness = new Harness([new BlockAddressAction(settings.Harness.Firewall, blocks, neverBlock)], settings.Harness, audit, clock);
        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        var model = new ScriptedModel("""{"step":"diagnosis","check":"none","summary":"guessing","cause":"x","severity":"medium","actions":[{"action":"block_address","reason":"hostile","arguments":[{"name":"address","value":"203.0.113.9"}]}]}""");
        // The rules explain this one alone, unless that is switched off.
        var byAi = new RulesFirst(null);
        byAi.Switch(false);
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, model, settings.Llm, [], clock, rulesFirst: byAi);
        var engine = new RuleEngine(settings.Monitor, 4);

        void Round()
        {
            var attacks = AttackRules.Find(Failed(Attacker, 9, Second), [], settings.Attacks, a => blocks.Active.Any(b => b.Address == a.ToString()), clock.Now);
            desk.Apply(engine.Evaluate(Snap(attacks)), engine);
        }

        Round();
        var incident = store.All.Single();
        await desk.InvestigateAsync(incident.Id, default);
        incident = store.Find(incident.Id)!;
        Assert.That(incident.State, Is.EqualTo(IncidentState.WaitingForApproval));
        Assert.That(firewall.Calls, Is.Empty);

        Assert.That((await desk.ApproveAsync(incident.Id, incident.Proposals.Single().Id, "ale", default))!.Succeeded, Is.True);
        Assert.That(blocks.Active.Single().Address, Is.EqualTo(Attacker));
        Round();
        Assert.That(store.All.Single().State, Is.EqualTo(IncidentState.Resolved));
    }

    [Test]
    public async Task A_person_blocks_an_attacker_whom_the_AI_would_leave_alone()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var audit = new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock);
        using var blocks = new BlockList(new IptablesFirewall(new FakeRunner(), () => true), Path.Combine(folder.Path, "blocks.json"), audit, clock);
        var settings = new Settings();
        settings.Harness.DryRun = false;
        var harness = new Harness([new BlockAddressAction(settings.Harness.Firewall, blocks, new NeverBlock(["198.51.100.0/24"]))], settings.Harness, audit, clock);
        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, new ScriptedModel("""{"step":"diagnosis","check":"none","summary":"harmless","cause":"x","severity":"low","actions":[]}"""), settings.Llm, [], clock);
        var engine = new RuleEngine(settings.Monitor, 10);
        desk.Apply(engine.Evaluate(Snap([new Attack(Attacker, "scanning", "y"), new Attack("198.51.100.7", "x", "y"), new Attack("203.0.113.0/24", "x", "y")])), engine);
        string IdOf(string key) => store.All.Single(i => i.RuleKey == key).Id;

        var id = IdOf($"attack:{Attacker}");
        Assert.ThrowsAsync<RejectedException>(() => desk.BlockAttackerAsync(id, "ale", false, default), "The AI still looks.");
        await desk.InvestigateAsync(id, default);
        desk.Resolve(id, "The problem is gone.");
        Assert.That((await desk.BlockAttackerAsync(id, "ale", false, default))!.Succeeded, Is.True);
        Assert.That(blocks.Active.Single().Address, Is.EqualTo(Attacker));
        Assert.That((store.Find(id)!.State, store.Find(id)!.Proposals.Single().State), Is.EqualTo((IncidentState.Resolved, ProposalState.Succeeded)));

        Assert.That(await desk.BlockAttackerAsync(IdOf("attack:203.0.113.0/24"), "ale", false, default), Is.Null, "A whole network is not blocked.");
        Assert.ThrowsAsync<RejectedException>(() => desk.BlockAttackerAsync(IdOf("attack:198.51.100.7"), "ale", false, default), "It is protected.");
        Assert.That(blocks.Active, Has.Count.EqualTo(1));
        Assert.That(new[] { "attack:login:2001:db8::1", "attack:1.2.3.4", "attack:1.2.3.0/24", "service:nginx", null }.Select(Attack.AddressOf), Is.EqualTo(new[] { "2001:db8::1", "1.2.3.4", null, null, null }));
    }

    [Test]
    public async Task A_range_is_blocked_only_by_a_person_or_after_several_of_its_addresses()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var audit = new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock);
        var runner = new FakeRunner();
        var path = Path.Combine(folder.Path, "blocks.json");
        using var blocks = new BlockList(new IptablesFirewall(runner, () => true), path, audit, clock);
        var settings = new Settings();
        settings.Harness.DryRun = false;
        settings.Harness.Modes["block_range"] = "auto";
        var action = new BlockRangeAction(settings.Harness.Firewall, blocks, new NeverBlock(["198.51.100.7"]));
        var harness = new Harness([action], settings.Harness, audit, clock);
        Assert.That(harness.Mode("block_range"), Is.EqualTo(ActionMode.Ask));

        Task Plan(string range, string evidence) => harness.PlanAsync("block_range", new Dictionary<string, string> { ["range"] = range }, new ActionContext([evidence]), default);
        const string two = "203.0.113.9: 20 logins, 203.0.113.10: 21, 198.51.100.8 and 198.51.100.9, 10.0.0.1 10.0.0.2";
        Assert.DoesNotThrowAsync(() => Plan("203.0.113.0/24", two));
        foreach (var bad in new[] { "203.0.0.0/16", "203.0.113.9/24", "203.0.113.9", "198.51.100.0/24", "10.0.0.0/24", "2001:db8::/48", "0.0.0.0/0", "x/24" })
            Assert.ThrowsAsync<RejectedException>(() => Plan(bad, two), bad);
        Assert.ThrowsAsync<RejectedException>(() => Plan("203.0.113.0/24", "203.0.113.9 and 203.0.113.9 again"), "one address only");

        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, new ScriptedModel("""{"step":"diagnosis","check":"none","summary":"x","cause":"x","severity":"low","actions":[]}"""), settings.Llm, [], clock);
        var engine = new RuleEngine(settings.Monitor, 10);
        desk.Apply(engine.Evaluate(Snap([new Attack(Attacker, "x", "y")])), engine);
        var id = store.All.Single().Id;
        await desk.InvestigateAsync(id, default);
        Assert.That((await desk.BlockAttackerAsync(id, "ale", true, default))!.Succeeded, Is.True);
        Assert.That(blocks.Active.Single().Address, Is.EqualTo("203.0.113.0/24"));

        using var again = new BlockList(new IptablesFirewall(runner, () => true), path, audit, clock);
        await again.RestoreAsync(default);
        Assert.That(await again.UnblockAsync("203.0.113.0/24", default), Is.True);
        Assert.That(again.Active, Is.Empty);
        Assert.That(new[] { "attack:1.2.3.4", "attack:login:1.2.3.4", "attack:1.2.3.0/24", "attack:2001:db8:1:2:3::4", "service:nginx" }.Select(Attack.RangeOf), Is.EqualTo(new[] { "1.2.3.0/24", "1.2.3.0/24", "1.2.3.0/24", "2001:db8:1:2::/64", null }));
    }

    [Test]
    public void Only_who_is_surely_hostile_counts_as_clear()
    {
        static IEnumerable<Request> Ask(string address, int status, params string[] paths) => paths.Select(p => new Request(Now, address, "GET", p, status, "x"));
        string[] probes = ["/.env", "/a/.env", "/.git/config", "/wp-login.php", "/phpmyadmin/x", "/cgi-bin/y"];
        bool IsClear(IEnumerable<Login> logins, IEnumerable<Request>? requests = null) => Find(logins, requests).Single().IsClear;

        Assert.That(IsClear(Failed(Attacker, 20, Second)), Is.True);
        Assert.That(IsClear(Failed(Attacker, 19, Second)), Is.False, "too few");
        Assert.That(IsClear([new Login(Now - 2 * Minute * 60, Attacker, true, "root", "password"), .. Failed(Attacker, 30, Second)]), Is.False, "somebody known");
        Assert.That(IsClear([], Ask(Attacker, 404, probes)), Is.True);
        Assert.That(IsClear([], [.. Ask(Attacker, 404, probes), .. Ask(Attacker, 200, "/wp-admin/index.php")]), Is.False, "the owner of the website");
        Assert.That(IsClear([], Ask(Attacker, 404, [.. Enumerable.Range(0, 40).Select(i => $"/old/{i}")])), Is.False, "broken links");
        string[] router = ["/boaform/admin/login.asp", "/boaform/admin/formSysCmd"];
        Assert.That(IsClear([], Ask(Attacker, 301, router)), Is.True, "two that only attackers send");
        Assert.That(Find([], Ask(Attacker, 301, router[0], router[0])), Is.Empty, "one of them, which another website can cause");
        Assert.That(IsClear([], Ask(Attacker, 404, "/wp-login.php", "/wp-admin/x", "/xmlrpc.php")), Is.False, "a website may have these");
        Assert.That(Find([], Ask(Attacker, 302, "/cgi-bin/a", "/cgi-bin/b")), Is.Empty, "a website may have these too");
        Assert.That(IsClear([], [.. Ask(Attacker, 404, router), .. Ask(Attacker, 200, "/.env")]), Is.False, "it got something");
        Assert.That(IsClear([], [.. Ask(Attacker, 404, router), .. Enumerable.Range(0, 3).Select(i => new Request(Now, Attacker, "GET", "/", 200, $"browser {i}"))]), Is.False, "several people share the address");
        var proxy = Find([], Ask("172.71.148.176", 404, probes)).Single();
        Assert.That((proxy.IsClear, proxy.Details.Contains("Cloudflare")), Is.EqualTo((false, true)));
        Assert.That(Find([.. Failed("198.51.100.1", 18, 20 * Minute), .. Failed("198.51.100.2", 18, 20 * Minute), .. Failed("198.51.100.3", 18, 20 * Minute)]).Single().IsClear, Is.False, "a range");
    }

    [Test]
    public async Task Clear_attackers_are_blocked_by_themselves_only_when_that_is_on_and_who_is_unblocked_stays_so()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var audit = new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock);
        using var blocks = new BlockList(new IptablesFirewall(new FakeRunner(), () => true), Path.Combine(folder.Path, "blocks.json"), audit, clock);
        var settings = new Settings();
        settings.Harness.DryRun = false;
        var harness = new Harness([new BlockAddressAction(settings.Harness.Firewall, blocks, new NeverBlock(["198.51.100.7"]))], settings.Harness, audit, clock);
        var file = Path.Combine(folder.Path, "auto.json");
        var auto = new AutoBlock(file, clock);
        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        var model = new ScriptedModel("""{"step":"diagnosis","check":"none","summary":"x","cause":"x","severity":"low","actions":[]}""");
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, model, settings.Llm, [], clock, autoBlock: auto);
        var engine = new RuleEngine(settings.Monitor, 2, auto);
        async Task Round(params string[] addresses)
        {
            var attacks = addresses.Where(a => blocks.Active.All(b => b.Address != a)).Select(a => new Attack(a, "password guessing", "y") { IsClear = !a.StartsWith("9.", StringComparison.Ordinal), LastAt = clock.Now }).ToList();
            desk.Apply(engine.Evaluate(Snap(attacks) with { At = clock.Now }), engine);
            await desk.BlockClearAsync(attacks, default);
        }

        await Round(Attacker);
        Assert.That(blocks.Active, Is.Empty, "off by default");
        await desk.InvestigateAsync(store.All.Single().Id, default);

        auto.Switch(true);
        Assert.That(new AutoBlock(file, clock).IsOn, Is.True, "after a restart");
        // More than the two of the hourly limit, one that is not clear, and one that is protected.
        string[] all = [Attacker, "203.0.113.10", "203.0.113.11", "203.0.113.12", "9.9.9.1", "198.51.100.7"];
        await Round(all);
        Assert.That(blocks.Active.Select(b => b.Address), Is.EquivalentTo(all[..4]));
        Assert.That(blocks.Active.All(b => b.Until == clock.Now.AddDays(1)));
        Assert.That(File.ReadAllText(Path.Combine(folder.Path, "audit.jsonl")), Does.Contain(AutoBlock.By));
        Assert.That(model.Requests, Has.Count.EqualTo(1), "The AI is not needed for them.");
        await Round(all);
        Assert.That(store.All.Single(i => i.RuleKey == "attack:198.51.100.7").Entries.Count(e => e.Text.StartsWith("It was not blocked", StringComparison.Ordinal)), Is.EqualTo(1));

        await blocks.UnblockAsync(Attacker, default);
        await Round(all);
        await Round(all);
        Assert.That(blocks.Active.Any(b => b.Address == Attacker), Is.False);
        Assert.That(store.FindOpen($"attack:{Attacker}")?.State, Is.EqualTo(IncidentState.NeedsYou), "It waits for a person.");

        settings.Harness.DryRun = true;
        await Round("203.0.113.20");
        Assert.That(blocks.Active.Any(b => b.Address == "203.0.113.20"), Is.False);
    }

    [Test]
    public void Neighbours_that_attack_are_named()
    {
        var found = Find([.. Failed(Attacker, 6, Second), .. Failed("203.0.113.10", 6, Second), .. Failed("198.51.100.1", 6, Second)]);
        Assert.That(found.Single(a => a.Source == Attacker).Details, Does.Contain("203.0.113.0/24 attack too: 203.0.113.10."));
        Assert.That(found.Single(a => a.Source == "198.51.100.1").Details, Does.Not.Contain("attack too"));
        Assert.That(found.Select(a => a.LastAt), Is.All.EqualTo(Now));
    }

    [Test]
    public async Task An_attacker_who_went_quiet_leaves_the_list_and_comes_back()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var settings = new Settings();
        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        var harness = new Harness([], settings.Harness, new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock), clock);
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, new ScriptedModel("""{"step":"diagnosis","check":"none","summary":"x","cause":"x","severity":"low","actions":[]}"""), settings.Llm, [], clock);
        var engine = new RuleEngine(settings.Monitor, 10);
        var last = Now;
        void Round(params Attack[] attacks)
        {
            desk.Apply(engine.Evaluate(Snap(attacks)), engine);
            desk.FollowAttacks(attacks);
        }

        Attack Seen(bool gotIn = false) => new(Attacker, "x", "y", gotIn) { LastAt = last };
        Round(Seen(), Seen(gotIn: true));
        foreach (var incident in store.All) await desk.InvestigateAsync(incident.Id, default);
        Incident Guessing() => store.All.Single(i => i.RuleKey == $"attack:{Attacker}");

        clock.Now += TimeSpan.FromHours(2);
        Round(Seen(), Seen(gotIn: true));
        Assert.That(Guessing().State, Is.EqualTo(IncidentState.NeedsYou));
        clock.Now += TimeSpan.FromHours(2);
        Round(Seen(), Seen(gotIn: true));
        Assert.That((Guessing().State, Guessing().IsQuietNow), Is.EqualTo((IncidentState.Resolved, true)));
        Assert.That(store.All.Single(i => i.RuleKey!.Contains("login")).State, Is.EqualTo(IncidentState.NeedsYou), "Somebody who got in stays.");

        last = clock.Now;
        Round(Seen());
        Assert.That((Guessing().State, Guessing().IsIgnored), Is.EqualTo((IncidentState.NeedsYou, false)));

        // What a person ignores does not come back while it goes on.
        Assert.That(desk.Ignore(Guessing().Id, "ale"), Is.True);
        Round(Seen());
        Assert.That(Guessing().State, Is.EqualTo(IncidentState.Resolved));
    }

    [Test]
    public async Task A_block_that_the_nightly_review_suggested_is_not_offered_in_the_morning_when_the_attack_is_over()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var audit = new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock);
        using var blocks = new BlockList(new IptablesFirewall(new FakeRunner(), () => true), Path.Combine(folder.Path, "blocks.json"), audit, clock);
        var settings = new Settings();
        var harness = new Harness([new BlockAddressAction(settings.Harness.Firewall, blocks, new NeverBlock([]))], settings.Harness, audit, clock);
        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        static string Block(string address) => $$$"""{"action":"block_address","reason":"hostile","arguments":[{"name":"address","value":"{{{address}}}"}]}""";
        var model = new ScriptedModel($$"""{"step":"diagnosis","check":"none","summary":"x","cause":"x","severity":"medium","actions":[{{Block(Attacker)}},{{Block("198.51.100.1")}}]}""");
        var desk = new IncidentDesk(store, new ProbeCatalog([new FakeProbe("failed_logins", $"{Attacker}: 30\n198.51.100.1: 30")]), new FirstChecks(settings), harness, model, settings.Llm, [], clock);
        await desk.InvestigateAsync(desk.Run(new AutomationSettings { Name = "Nightly", Kind = Routine.Security, At = "03:00" })!.Id, default);
        ProposalState[] States() => store.All.Single().Proposals.Select(p => p.State).ToArray();
        Assert.That(States(), Is.EqualTo(new[] { ProposalState.Pending, ProposalState.Pending }));

        clock.Now += TimeSpan.FromHours(2);
        desk.FollowAttacks([]);
        Assert.That(States(), Is.All.EqualTo(ProposalState.Pending));

        clock.Now += TimeSpan.FromHours(2);
        desk.FollowAttacks([new Attack("198.51.100.0/24", "x", "y") { LastAt = clock.Now }]);
        Assert.That(States(), Is.EqualTo(new[] { ProposalState.Expired, ProposalState.Pending }), "Who is still there can still be blocked.");
        Assert.That(store.All.Single().State, Is.EqualTo(IncidentState.WaitingForApproval));

        clock.Now += TimeSpan.FromHours(4);
        desk.FollowAttacks([]);
        Assert.That((States()[1], store.All.Single().State), Is.EqualTo((ProposalState.Expired, IncidentState.Answered)));
    }

    [Test]
    public async Task A_file_that_was_given_away_stays_a_problem_until_a_person_looked_at_it()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var audit = new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock);
        using var blocks = new BlockList(new IptablesFirewall(new FakeRunner(), () => true), Path.Combine(folder.Path, "blocks.json"), audit, clock);
        var settings = new Settings();
        settings.Harness.DryRun = false;
        var harness = new Harness([new BlockAddressAction(settings.Harness.Firewall, blocks, new NeverBlock([]))], settings.Harness, audit, clock);
        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, new ScriptedModel("""{"step":"diagnosis","check":"none","summary":"x","cause":"x","severity":"high","actions":[]}"""), settings.Llm, [], clock);
        var engine = new RuleEngine(settings.Monitor, 10);
        void Round(params Attack[] attacks) => desk.Apply(engine.Evaluate(Snap(attacks)), engine);
        static Attack Leak(string address) => new(address, "x", "y") { IsAnswered = true, LastAt = Now };
        Incident Of(string address) => store.All.Single(i => i.RuleKey == $"attack:answered:{address}");

        Round(Leak(Attacker), Leak("198.51.100.1"), new Attack("198.51.100.2", "x", "y") { LastAt = Now });
        foreach (var incident in store.All) await desk.InvestigateAsync(incident.Id, default);
        Round();
        Assert.That(store.All.Single(i => i.RuleKey == "attack:198.51.100.2").State, Is.EqualTo(IncidentState.Resolved));
        Assert.That(Of(Attacker).State, Is.EqualTo(IncidentState.NeedsYou));
        Assert.That(Of(Attacker).Entries[^1].Text, Does.Contain("stays open"));

        Round(Leak(Attacker));
        Assert.That(Of(Attacker).State, Is.EqualTo(IncidentState.NeedsYou), "The same problem, not a second one.");
        Round();

        Assert.That(desk.Ignore(Of(Attacker).Id, "ale"), Is.True);
        await desk.BlockAttackerAsync(Of("198.51.100.1").Id, "ale", range: false, default);
        Round();
        Assert.That((Of(Attacker).State, Of("198.51.100.1").State), Is.EqualTo((IncidentState.Resolved, IncidentState.Resolved)), "A person dealt with it.");
    }

    [Test]
    public void Many_attacks_do_not_flood_you_and_an_unreadable_log_changes_nothing()
    {
        var engine = new RuleEngine(new MonitorSettings(), 2);
        var attacks = Enumerable.Range(1, 5).Select(i => new Attack($"203.0.113.{i}", "x", "y")).ToList();
        Assert.That(engine.Evaluate(Snap(attacks)).Opened, Has.Count.EqualTo(2));
        Assert.That(engine.Evaluate(Snap([.. attacks, new Attack("198.51.100.1", "x", "y", GotIn: true)])).Opened.Single().Key, Is.EqualTo("attack:login:198.51.100.1"));
        Assert.That(engine.Evaluate(Snap(null)).ClosedKeys, Is.Empty);
        Assert.That(engine.Evaluate(Snap([])).ClosedKeys, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task The_logs_are_read_once_a_minute()
    {
        var (clock, reader) = (new FakeClock { Now = Now }, new FakeAttacks { Found = null });
        var watch = new AttackWatch(reader, clock);
        Assert.That(await watch.LookAsync(default), Is.Null);
        Assert.That(watch.Problem, Is.EqualTo("The journal cannot be read."));
        reader.Found = [new Attack(Attacker, "x", "y")];
        Assert.That(await watch.LookAsync(default), Is.Null, "not yet");
        clock.Now += Minute;
        Assert.That(await watch.LookAsync(default), Has.Count.EqualTo(1));
        Assert.That(watch.Problem, Is.Null);
    }

    private static Snapshot Snap(IReadOnlyList<Attack>? attacks) => new(Now, new MachineMetrics(0, 0, 0, [], 0, 0), [], []) { Attacks = attacks };
}
