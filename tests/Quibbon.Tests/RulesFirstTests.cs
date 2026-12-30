using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Incidents;
using Quibbon.Metrics;
using Quibbon.Probes;
using Quibbon.Rules;

namespace Quibbon.Tests;

/// <summary>What the rules explain without the LLM, and who gets the credit for it.</summary>
public class RulesFirstTests
{
    private const string Attacker = "203.0.113.9";
    private const string Answer = """{"step":"diagnosis","check":"none","summary":"x","cause":"x","severity":"low","actions":[]}""";
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 2, 0, TimeSpan.Zero);
    private static readonly string[] Probes = ["/.env", "/a/.env", "/.git/config", "/wp-login.php"];

    private static IEnumerable<Login> Failed(string address, int count) => Enumerable.Range(0, count).Select(i => new Login(Now.AddSeconds(-i), address, false));

    private static IEnumerable<Request> Ask(int status, long size, params string[] paths) => paths.Select(p => new Request(Now, Attacker, "GET", p, status, "x") { Size = size });

    private static Attack Find(IEnumerable<Login>? logins = null, IEnumerable<Request>? requests = null) =>
        AttackRules.Find(logins ?? [], requests ?? [], new AttackSettings(), _ => false, Now).First(a => a.Source.StartsWith("203.", StringComparison.Ordinal));

    [Test]
    public void Only_who_got_nothing_is_known()
    {
        Assert.That(Find(Failed(Attacker, 12)).Known, Is.EqualTo(new KnownAttack(Attacker, "password guessing", [], true)).Using<KnownAttack>((a, b) => a.ToString() == b.ToString() ? 0 : 1));
        Assert.That(Find(Failed(Attacker, 6)).Known?.IsWorthBlocking, Is.False, "a handful");
        Assert.That(Find(null, Ask(404, 9, Probes)).Known?.IsWorthBlocking, Is.True);
        Assert.That(Find([.. Failed(Attacker, 12), new Login(Now.AddHours(-3), Attacker, true, "root", "publickey")]).Known, Is.Null, "somebody signs in from there");
        Assert.That(Find([new Login(Now.AddHours(-3), Attacker, true, "root", "publickey")], Ask(404, 9, Probes)).Known, Is.Null, "a scanner who signed in");
        Assert.That(Find(null, Enumerable.Range(0, 30).Select(i => new Request(Now.AddSeconds(-i), Attacker, "POST", "/login", 401))).Known, Is.Null, "nobody knows whether a login worked");
        Assert.That(Find(null, [.. Ask(404, 9, Probes), new Request(Now, Attacker, "PROPFIND", "/", 207)]).Known, Is.Null, "an unusual request that worked");
    }

    [Test]
    public void An_answer_to_a_scanner_is_news_but_not_a_page_that_the_website_really_has()
    {
        var leak = Find(null, [.. Ask(404, 9, Probes), .. Ask(200, 321, "/app/.env")]);
        Assert.That((leak.Key, leak.IsAnswered, leak.Known, leak.MayActAlone), Is.EqualTo(($"attack:answered:{Attacker}", true, (KnownAttack?)null, false)));
        Assert.That(leak.Details, Does.Contain("did not refuse /app/.env"));
        Assert.That((Attack.AddressOf(leak.Key), Attack.RangeOf(leak.Key)), Is.EqualTo((Attacker, "203.0.113.0/24")));
        var switches = new AlertSwitches(null);
        Assert.That((switches.IsSilent(leak.Key), switches.IsSilent($"attack:{Attacker}")), Is.EqualTo((false, true)), "a message at once");

        var page = Find(null, [.. Ask(404, 9, Probes), .. Ask(200, 321, "/wp-admin/index.php")]);
        Assert.That((page.IsAnswered, page.Known), Is.EqualTo((false, (KnownAttack?)null)), "the AI looks, without a message at once");
    }

    [Test]
    public void A_website_that_answers_everything_with_one_page_tells_a_scanner_nothing()
    {
        Request[] visitors = [new(Now, "198.51.100.1", "GET", "/about", 200) { Size = 1597 }, new(Now, "198.51.100.2", "GET", "/prices", 200) { Size = 1597 }];
        Assert.That(Find(null, [.. visitors, .. Ask(200, 1597, Probes)]).Known, Is.Not.Null);
        Assert.That(Find(null, [visitors[0], .. Ask(200, 1597, Probes)]).IsAnswered, Is.True, "one page of that size may be chance");
        Assert.That(Find(null, Ask(200, 1597, [.. Probes, "/%2eenv", "/b/%2eenv"])).IsAnswered, Is.True, "the same file under a hidden name");
        Assert.That(Find(null, [.. visitors.Select(v => v with { Size = 0 }), .. Ask(200, 0, Probes)]).IsAnswered, Is.True, "a size that the log does not say");
        Assert.That(WebLog.Read($"{Attacker} - - [23/Dec/2026:12:00:00 +0000] \"GET /x HTTP/1.1\" 200 1597 \"-\" \"x\"", TimeZoneInfo.Utc)?.Size, Is.EqualTo(1597));
    }

    [Test]
    public void A_range_is_only_suggested_when_nobody_signs_in_from_it()
    {
        Login[] two = [.. Failed(Attacker, 12), .. Failed("203.0.113.10", 12)];
        Assert.That(Find(two).Known?.Neighbours, Has.Count.EqualTo(1));
        Assert.That(Find([.. two, new Login(Now, "203.0.113.77", true, "root", "publickey")]).Known?.Neighbours, Is.Empty);
    }

    private sealed record Desk(IncidentDesk Incidents, IncidentStore Store, ScriptedModel Model, RuleEngine Engine, RulesFirst Switch, FakeClock Clock, Settings Settings, ProblemBook Book)
    {
        public Incident Open(Attack attack)
        {
            Incidents.Apply(Engine.Evaluate(new Snapshot(Clock.Now, new MachineMetrics(10, 100, 80, [], 0, 0), [], []) { Attacks = [attack] }), Engine);
            return Store.FindOpen(attack.Key)!;
        }
    }

    private static Desk Open(TempFolder folder, params string[] protectedOnes)
    {
        var clock = new FakeClock { Now = Now };
        var settings = new Settings();
        settings.Harness.DryRun = false;
        var audit = new AuditLog(Path.Combine(folder.Path, "audit.jsonl"), clock);
        var blocks = new BlockList(new IptablesFirewall(new FakeRunner(), () => true), Path.Combine(folder.Path, "blocks.json"), audit, clock);
        var never = new NeverBlock(protectedOnes);
        var harness = new Harness([new BlockAddressAction(settings.Harness.Firewall, blocks, never), new BlockRangeAction(settings.Harness.Firewall, blocks, never)], settings.Harness, audit, clock);
        var store = new IncidentStore(Path.Combine(folder.Path, "incidents.json"));
        var book = new ProblemBook(Path.Combine(folder.Path, "identified.json"), clock, () => store.All);
        store.Changed = book.Follow;
        var model = new ScriptedModel(Answer, Answer, Answer);
        var rules = new RulesFirst(Path.Combine(folder.Path, "rules-first.json"));
        return new Desk(new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, model, settings.Llm, [], clock, rulesFirst: rules), store, model, new RuleEngine(settings.Monitor), rules, clock, settings, book);
    }

    [Test]
    public async Task The_rules_explain_a_known_attack_and_suggest_the_block_without_the_AI()
    {
        using var folder = new TempFolder();
        var desk = Open(folder);
        var incident = desk.Open(Find(Failed(Attacker, 12)));
        await desk.Incidents.InvestigateAsync(incident.Id, default, askLlm: false);
        incident = desk.Store.Find(incident.Id)!;
        Assert.That(desk.Model.Requests, Is.Empty);
        Assert.That((incident.State, incident.IdentifiedBy, incident.Proposals.Single().Action, incident.Proposals.Single().State), Is.EqualTo((IncidentState.WaitingForApproval, IdentifiedBy.Rules, "block_address", ProposalState.Pending)));
        Assert.That(incident.Diagnosis!.Summary, Does.StartWith($"{Attacker} attacks this server: password guessing. It did not get in"));
        Assert.That((desk.Book.Totals.Today, desk.Book.Totals.Total), Is.EqualTo((new ProblemCount(1, 0), new ProblemCount(1, 0))));

        // A person who asks gets the AI, and then the mark and the count say so.
        Assert.That(desk.Incidents.Say(incident.Id, "Who is that?"));
        await desk.Incidents.InvestigateAsync(incident.Id, default);
        Assert.That(desk.Model.Requests, Has.Count.EqualTo(1));
        Assert.That((desk.Store.Find(incident.Id)!.IdentifiedBy, desk.Book.Totals.Total), Is.EqualTo((IdentifiedBy.Ai, new ProblemCount(0, 1))));
        Assert.That(new IncidentStore(Path.Combine(folder.Path, "incidents.json")).Find(incident.Id)!.IdentifiedBy, Is.EqualTo(IdentifiedBy.Ai), "after a restart");
    }

    [Test]
    public async Task A_range_is_suggested_for_neighbours_and_the_address_when_the_range_is_protected()
    {
        async Task<Proposal> Suggested(params string[] protectedOnes)
        {
            using var folder = new TempFolder();
            var desk = Open(folder, protectedOnes);
            var id = desk.Open(Find([.. Failed(Attacker, 12), .. Failed("203.0.113.10", 12)])).Id;
            await desk.Incidents.InvestigateAsync(id, default, askLlm: false);
            return desk.Store.Find(id)!.Proposals.Single();
        }

        Assert.That((await Suggested()).Arguments["range"], Is.EqualTo("203.0.113.0/24"));
        Assert.That((await Suggested("203.0.113.200")).Arguments["address"], Is.EqualTo(Attacker));
    }

    [Test]
    public async Task The_AI_is_asked_when_it_is_switched_off_or_the_server_has_trouble()
    {
        using var folder = new TempFolder();
        var desk = Open(folder);
        desk.Switch.Switch(false);
        Assert.That(new RulesFirst(Path.Combine(folder.Path, "rules-first.json")).IsOn, Is.False, "after a restart");
        var incident = desk.Open(Find(Failed(Attacker, 12)));
        Assert.That((incident.Known, incident.IdentifiedBy), Is.EqualTo(((KnownAttack?)null, IdentifiedBy.Nobody)));
        await desk.Incidents.InvestigateAsync(incident.Id, default);
        Assert.That((desk.Model.Requests.Count, desk.Store.Find(incident.Id)!.IdentifiedBy), Is.EqualTo((1, IdentifiedBy.Ai)));

        var settings = new Settings();
        settings.Monitor.Cpu.Minutes = 0;
        var changes = new RuleEngine(settings.Monitor).Evaluate(new Snapshot(Now, new MachineMetrics(99, 100, 80, [], 0, 0), [], []) { Attacks = [Find(null, Ask(404, 9, Probes))] });
        Assert.That(changes.Opened.Select(p => (p.Key, p.Known)), Is.EqualTo(new[] { ("cpu", (KnownAttack?)null), ($"attack:{Attacker}", null) }));
    }

    [Test]
    public void The_count_begins_with_the_problems_that_are_there_and_outlives_them()
    {
        using var folder = new TempFolder();
        var clock = new FakeClock { Now = Now };
        var file = Path.Combine(folder.Path, "identified.json");
        Incident Old(string id, double daysAgo, long answers) => new(id, "cpu", "CPU", Now.AddDays(-daysAgo), "x") { Diagnosis = new Diagnosis("x", "", "low"), Tokens = answers > 0 ? new TokenCount((int)answers) : null };
        Incident[] earlier = [Old("a", 2, 3), Old("b", 40, 1), new("q", null, "A question", Now, "x") { Tokens = new TokenCount(1) }, new("w", "cpu", "waits", Now, "x")];
        var fresh = new Incident("n", $"attack:{Attacker}", "x", Now, "x") { Known = new KnownAttack(Attacker, "x", [], true) };
        new ProblemBook(file, clock, () => [.. earlier, fresh]).Follow(null, fresh);

        var totals = new ProblemBook(file, clock, () => []).Totals;
        Assert.That((totals.LastHour, totals.Week, totals.Month, totals.Total), Is.EqualTo((new ProblemCount(1, 0), new ProblemCount(1, 1), new ProblemCount(1, 1), new ProblemCount(1, 2))));
    }

    [Test]
    public void What_was_blocked_at_once_by_an_older_version_counts_for_the_rules()
    {
        var old = new Incident("a", $"attack:{Attacker}", "x", Now, "x").With(new Entry(Now, EntryKind.Note, "", "This is clearly an attack. It is blocked without asking you or the AI, because automatic blocking is on."));
        Assert.That(old.IdentifiedBy, Is.EqualTo(IdentifiedBy.Rules));
        var text = Fleet.AttackDigest.Write([("web1", new Fleet.AttackDay(true, 3, 3, 1, 0) { ByRules = 2, ByAi = 1 })]);
        Assert.That(text, Does.Contain("Identified by rules: 2, by the AI: 1."));
    }
}
