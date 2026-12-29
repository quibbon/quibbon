using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Phones;
using Quibbon.Updates;

namespace Quibbon.Tests;

/// <summary>Two clients, a server of the team and the hub itself. Everybody gets exactly what is about their own servers.</summary>
public class ClientAlertsTests
{
    /// <summary>A server with one problem, and these proposals.</summary>
    private sealed class WithFix(params Proposal[] proposals) : IServer
    {
        public bool IsAway { get; set; }

        public Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation) => Task.FromResult(IsAway ? new ServerResponse(ServerResponse.NotConnected)
            : ServerResponse.Of(new Incident(request.Name, "x", "The shop is down", default, "x") { State = IncidentState.WaitingForApproval, Proposals = [.. proposals] }));
    }

    private sealed class NoServer : IServer
    {
        public Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation) => Task.FromResult(new ServerResponse(ServerResponse.NotConnected));
    }

    private sealed class Heard : IAnnouncer
    {
        public List<string> Texts { get; } = [];
        public void Announce(string text, bool quiet = false) => Texts.Add(text);
    }

    private const string Url = "https://care.example.com";
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private MailReceiver _mail = null!;
    private PushReceiver _push = null!;
    private AccountBook _book = null!;
    private ClientBook _clients = null!;
    private Hub _hub = null!;
    private Settings _settings = null!;
    private ClientAlerts _alerts = null!;
    private Client _miller = null!, _jones = null!;
    private Account _mia = null!, _max = null!, _jo = null!;

    private static string PeerOf(string server) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(server)));

    private string In(string name) => Path.Combine(_folder.Path, name);

    [SetUp]
    public async Task SetUpAsync()
    {
        (_folder, _mail, _push, _clock.Now) = (new TempFolder(), new MailReceiver(), new PushReceiver(), new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        (_book, _clients) = (new AccountBook(In("accounts.json"), _clock), new ClientBook(In("clients.json"), _clock));
        (_miller, _jones) = (_clients.Add("Miller Bikes"), _clients.Add("Jones Law"));
        File.WriteAllText(In("servers.json"), JsonSerializer.Serialize(new[] { ("bikes", _miller.Id), ("law", _jones.Id), ("ours", "") }.Select(s => new { Name = s.Item1, Peer = PeerOf(s.Item1), HasConnected = true, Client = s.Item2 })));
        _hub = new Hub(In("servers.json"), null, _clock);
        _hub.Put(new Member(Hub.Local, new NoServer()) { Summary = SummaryOf(), LastSeen = _clock.Now });
        foreach (var name in new[] { "bikes", "law", "ours" }) Put(name);
        _settings = new Settings
        {
            Hub = { Enabled = true }, ClientAccess = { Url = Url },
            Email = new EmailSettings { Host = "127.0.0.1", Port = _mail.Port, Encrypted = false, From = "alerts@example.com", To = ["team@example.com"] },
        };
        await _book.JoinAsync(_book.Add("anna", Role.Administrator).Code, "a long password here", default);
        _mia = Join("mia", _miller, "mia@example.com", withBrowser: true);
        _max = Join("max", _miller, "max@example.com", withBrowser: false);
        _jo = Join("jo", _jones, "jo@example.com", withBrowser: true);
        _alerts = Start();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _alerts.StopAsync(default);
        _alerts.Dispose();
        await _mail.DisposeAsync();
        _push.Dispose();
        _book.Dispose();
        _folder.Dispose();
    }

    private ClientAlerts Start(params TimeSpan[] waits) => new(_settings, _hub, _clients, _book, new WebPush(WebPush.LoadOrCreateKey(In("client-push-key.pem")), new HttpClient(_push, disposeHandler: false), Url, _clock), In("client-alerts.json"), _clock, NullLogger<ClientAlerts>.Instance)
    {
        Waits = waits.Length > 0 ? waits : [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)],
    };

    private Account Join(string name, Client client, string email, bool withBrowser)
    {
        var (account, code) = _book.Add(name, Role.Viewer, client.Id, email);
        account = _book.Join(code, new KeptPasskey(System.Text.Encoding.UTF8.GetBytes(name), [2], _clock.Now, 0, [], true, false, false), "Laptop")!.Value.Account;
        if (email.Length > 0) account = _book.SetMail(account.Id, true)!;
        return withBrowser ? _book.AddDevice(account.Id, account.Stamp, account.Passkeys[0].Id, _push.Browser(name))! : account;
    }

    /// <summary>Nobody can remove their only one.</summary>
    private void AddPasskey(Account account) => Assert.That(_book.AddPasskey(account.Id, account.Stamp, new KeptPasskey([9, 9], [2], _clock.Now, 0, [], true, false, false), "Phone"), Is.Not.Null);

    private static ServerSummary SummaryOf(params OpenIncident[] open) => new("machine-secret", "Linux", false, 0, 0, 0, "", false, true, open, [], []);

    private static OpenIncident Problem(string id, string title, IncidentState state = IncidentState.WaitingForApproval, bool silent = false) => new(id, title, state, "diagnosis-secret") { IsSilent = silent };

    private void Put(string name, params OpenIncident[] open) => _hub.Put(new Member(name, new NoServer(), Peer.Parse(PeerOf(name))) { Summary = SummaryOf(open), LastSeen = _clock.Now });

    private void Lose(string name)
    {
        var before = _hub.Find(name)!;
        _hub.Put(new Member(name, new RemoteServer(), before.Peer) { Summary = before.Summary, LastSeen = before.LastSeen });
    }

    private async Task LookAsync()
    {
        _alerts.Look();
        await _alerts.WhenSentAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>What everybody got since the last time, as "who way: title".</summary>
    private List<string> Take()
    {
        var all = _mail.Mails.Select(m => $"{m.To.Split('@')[0]} mail: {m.Subject}").Concat(_push.Texts.Select(t => $"{t.Of} push: {(string)System.Text.Json.Nodes.JsonNode.Parse(t.Text)!["title"]!}")).Order(StringComparer.Ordinal).ToList();
        _mail.Mails.Clear();
        _push.Texts.Clear();
        return all;
    }

    private static string[] OfMiller(string title) => [$"max mail: {title}", $"mia mail: {title}", $"mia push: {title}"];

    private static string[] OfJones(string title) => [$"jo mail: {title}", $"jo push: {title}"];

    [Test]
    public async Task Everybody_hears_of_every_kind_of_news_about_their_own_servers_and_of_nothing_else()
    {
        var team = new Heard();
        using var watch = new HubService(_hub, _settings.Hub, [team], new Told(In("told.json")), _clock, NullLogger<HubService>.Instance);
        await LookAsync();
        Assert.That(Take(), Is.Empty);

        // Something of each kind happens everywhere at the same time.
        string[] all = ["bikes", "law", "ours", Hub.Local];
        void Everywhere(Func<string, OpenIncident[]> open)
        {
            foreach (var name in all) _hub.Put(new Member(name, new NoServer(), name == Hub.Local ? null : Peer.Parse(PeerOf(name))) { Summary = SummaryOf(open(name)), LastSeen = _clock.Now });
        }

        var raw = new List<(string Of, string Text)>();
        async Task Expect(Func<string, string> title)
        {
            await watch.RefreshAsync(default);
            await LookAsync();
            raw.AddRange(_mail.Mails.Select(m => (m.To.Split('@')[0], $"{m.Subject}\n{m.Body}\n{m.Raw}")));
            raw.AddRange(_push.Texts);
            Assert.That(Take(), Is.EqualTo(OfJones(title("law")).Concat(OfMiller(title("bikes")))));
        }

        Everywhere(n => [Problem("i1", $"{n}-shop is down")]);
        await Expect(n => $"{n}: {n}-shop is down");
        Everywhere(n => [Problem("i1", $"{n}-shop is down", IncidentState.NeedsYou)]);
        await Expect(n => $"{n}: {n}-shop is down");
        Everywhere(_ => []);
        await Expect(n => $"{n}: {n}-shop is down");
        foreach (var name in all[..3]) Lose(name);
        _clock.Now += TimeSpan.FromMinutes(4);
        await Expect(n => $"{n} is offline");
        Everywhere(_ => []);
        await Expect(n => $"{n} is back");

        foreach (var (of, text) in raw)
        {
            string[] foreign = of == "jo" ? ["bikes", "Miller", "mia", "max"] : ["law", "Jones", "jo@"];
            foreach (var word in foreign.Concat(["ours", "local", "Miller Bikes", "Jones Law", "machine-secret", "diagnosis-secret", "anna", "team@", Environment.MachineName, "approve", "you decide"])) Assert.That(text, Does.Not.Contain(word).IgnoreCase, of);
        }

        // Word for word what the team got before clients had alerts.
        Assert.That(team.Texts, Is.EquivalentTo(all[..3].SelectMany(n => new[]
        {
            $"🟠 {n}: {n}-shop is down\nA fix waits for your approval on the hub's dashboard.", $"🟠 {n}: {n}-shop is down\nThis needs you on the hub's dashboard.",
            $"🔴 {n} has not been connected to the hub for 3 min. The server or its network may be down.", $"🟢 {n} is connected again.",
        })));
    }

    [Test]
    public async Task Only_who_may_approve_the_fix_is_asked_to()
    {
        _book.SetMayApprove(_mia.Id, true);
        const string Asked = "A fix waits for your approval.", Told = "Waiting for approval.";
        static Proposal Fix(string action, ProposalState state = ProposalState.Pending) => new("p1", action, new Dictionary<string, string> { ["service"] = "shop" }, "r", "x", "", state);
        var number = 0;
        async Task<(string Mia, string Max)> TellAsync(WithFix server)
        {
            void Set(params OpenIncident[] open) => _hub.Put(new Member("bikes", server, Peer.Parse(PeerOf("bikes"))) { Summary = SummaryOf(open), LastSeen = _clock.Now });
            Set();
            await LookAsync();
            Set(Problem($"i{++number}", $"down {number}"));
            await LookAsync();
            var bodies = _mail.Mails.Where(m => m.Subject.Contains($"down {number}", StringComparison.Ordinal)).ToDictionary(m => m.To.Split('@')[0], m => m.Body.Contains(Asked, StringComparison.Ordinal) ? Asked : m.Body.Contains(Told, StringComparison.Ordinal) ? Told : m.Body);
            Assert.That(_push.Texts.Single(t => t.Text.Contains($"down {number}", StringComparison.Ordinal)).Text, Does.Contain(bodies["mia"]));
            return (bodies["mia"], bodies["max"]);
        }

        Assert.That(await TellAsync(new WithFix(Fix("restart_service"))), Is.EqualTo((Asked, Told)));
        Assert.That(await TellAsync(new WithFix(Fix("run_command"))), Is.EqualTo((Told, Told)), "a fix for the team");
        Assert.That(await TellAsync(new WithFix(Fix("restart_service", ProposalState.Declined))), Is.EqualTo((Told, Told)), "decided already");
        Assert.That(await TellAsync(new WithFix(Fix("restart_service")) { IsAway = true }), Is.EqualTo((Told, Told)), "the server does not say");
        _book.SetMayApprove(_mia.Id, false);
        Assert.That(await TellAsync(new WithFix(Fix("restart_service"))), Is.EqualTo((Told, Told)), "the right is gone");
    }

    [Test]
    public async Task The_people_of_a_client_hear_once_that_their_AI_is_nearly_used_up_and_the_others_do_not()
    {
        var use = new ClientUse(In("client-use.json"), _clock);
        var team = new Heard();
        _clients.SetLimits(_miller.Id, null, 1_234_567);
        use.Settle(use.Take(_clients.Find(_miller.Id)!, 1)!, 1_000_000, false);
        using var care = new ClientCare(_clients, use, new AiKeys(In("keys.json"), "m", 60, new HttpClient(), _clock), new Told(In("told.json")), [team], _alerts, _clock, NullLogger<ClientCare>.Instance);
        care.Look();
        care.Look();
        await _alerts.WhenSentAsync().WaitAsync(TimeSpan.FromSeconds(30));
        foreach (var text in _mail.Mails.Select(m => m.Body).Concat(_push.Texts.Select(t => t.Text))) Assert.That(text, Does.Contain("until 1 January 2027 (UTC)").And.Not.Contain("1234567").And.Not.Contain("1000000").And.Not.Contain("Miller"));
        Assert.That(Take(), Is.EqualTo(OfMiller("81% of the AI for this month is used")));
        Assert.That(team.Texts, Has.Count.EqualTo(1).And.One.Contains("Miller Bikes"));
        use.Settle(use.Take(_clients.Find(_miller.Id)!, 1)!, 1_000_000, false);
        care.Look();
        await _alerts.WhenSentAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That((Take().Count, team.Texts.Count), Is.EqualTo((0, 2)), "only the team hears of the end");
    }

    [Test]
    public async Task After_the_last_day_a_client_gets_no_alerts_and_the_other_one_does()
    {
        _clients.SetLimits(_miller.Id, null, null, new DateOnly(2026, 12, 23));
        await LookAsync();
        Put("bikes", Problem("i1", "last day"));
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfMiller("bikes: last day")));

        _clock.Now = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        Put("bikes", Problem("i2", "too late"));
        Put("law", Problem("i1", "law"));
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfJones("law: law")));
        Assert.That(() => _alerts.TestAsync(_mia.Id, default), Throws.TypeOf<RejectedException>());

        // What happened in the meantime does not come all at once.
        _clients.SetLimits(_miller.Id, null, null);
        await LookAsync();
        Assert.That(Take(), Is.Empty);
        Put("bikes", Problem("i2", "too late"), Problem("i3", "new"));
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfMiller("bikes: new")));
    }

    [Test]
    public async Task The_people_of_a_client_hear_once_that_their_access_ends()
    {
        var team = new Heard();
        _clients.SetLimits(_miller.Id, null, null, new DateOnly(2026, 12, 30));
        foreach (var day in new[] { 22, 23, 24, 29, 30, 31 })
        {
            _clock.Now = new DateTimeOffset(2026, 12, day, 8, 0, 0, TimeSpan.Zero);
            using var keys = new AiKeys(In("keys.json"), "m", 60, new HttpClient(), _clock);
            using var care = new ClientCare(_clients, new ClientUse(In("client-use.json"), _clock), keys, new Told(In("told.json")), [team], _alerts, _clock, NullLogger<ClientCare>.Instance);
            care.Look();
            await _alerts.WhenSentAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(Take(), Is.EqualTo(day == 23 ? OfMiller("Your access lasts until 30 December 2026 (UTC)") : []), $"{day}");
        }

        Assert.That(team.Texts, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task A_message_says_what_it_must_and_no_more()
    {
        await LookAsync();
        Put("bikes", Problem("i1", "The shop answers 10.0.0.7 with errors"));
        await LookAsync();
        var mail = _mail.Mails.Single(m => m.To == "max@example.com");
        Assert.That(mail.Body.ReplaceLineEndings("\n"), Is.EqualTo("bikes: The shop answers 10.0.0.7 with errors\nWaiting for approval.\n2026-12-23 08:00 UTC\n\nhttps://care.example.com/#bikes/problems/bikes/i1\n\n-- \nTo switch these e-mails off, open \"Your account\" on that page.\n"));
        Assert.That(mail.Raw, Does.StartWith("EHLO care.example.com").And.Contain("Auto-Submitted: auto-generated"));
        Assert.That(_push.Texts.Single().Text, Is.EqualTo("""{"title":"bikes: The shop answers an address with errors","body":"Waiting for approval. (08:00 UTC)","url":"/#bikes/problems/bikes/i1","tag":"bikes i1"}"""));
        Take();
        Put("bikes", Problem("i1", "x", IncidentState.NeedsYou));
        await LookAsync();
        Assert.That(_mail.Mails.First().Body, Does.Contain("Needs a person."));
        Take();
        Put("bikes");
        await LookAsync();
        Assert.That(_mail.Mails.First().Body, Does.Contain("This problem is closed."));
    }

    [Test]
    public async Task Silent_problems_and_those_that_Quibbon_works_on_are_not_told()
    {
        await LookAsync();
        Put("bikes", Problem("i1", "silent", silent: true), Problem("i2", "in work", IncidentState.Investigating), Problem("i3", "in work", IncidentState.Verifying));
        await LookAsync();
        Put("bikes");
        await LookAsync();
        Assert.That(Take(), Is.Empty);

        Put("bikes", Problem("i4", "loud"));
        await LookAsync();
        Assert.That(Take(), Has.Count.EqualTo(3));
        Put("bikes", Problem("i4", "loud", silent: true));
        await LookAsync();
        Put("bikes");
        await LookAsync();
        Assert.That(Take(), Is.Empty, "it became silent");
    }

    [Test]
    public async Task Servers_with_alerts_of_their_own_are_told_too()
    {
        await LookAsync();
        _hub.Put(new Member("bikes", new NoServer(), Peer.Parse(PeerOf("bikes"))) { Summary = SummaryOf(Problem("i1", "down")) with { AlertsItself = true }, LastSeen = _clock.Now });
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfMiller("bikes: down")));
    }

    [Test]
    public async Task Everything_is_told_once_also_over_a_restart()
    {
        await LookAsync();
        Put("bikes", Problem("i1", "down"));
        Lose("law");
        _clock.Now += TimeSpan.FromMinutes(4);
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfJones("law is offline").Concat(OfMiller("bikes: down"))));
        for (var i = 0; i < 3; i++) await LookAsync();
        await _alerts.StopAsync(default);
        _alerts.Dispose();

        // The hub has heard of nobody yet.
        _hub = new Hub(In("servers.json"), null, _clock);
        _alerts = Start();
        await LookAsync();
        _clock.Now += TimeSpan.FromMinutes(1);
        Put("bikes", Problem("i1", "down"));
        await LookAsync();
        Assert.That(Take(), Is.Empty);

        // What ended while it was away is told.
        Put("bikes");
        Put("law");
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfJones("law is back").Concat(OfMiller("bikes: down"))));
    }

    [Test]
    public async Task A_new_client_hears_nothing_of_the_time_before()
    {
        Put("ours", Problem("old", "from before"), Problem("busy", "from before", IncidentState.Investigating));
        Lose("law");
        _clock.Now += TimeSpan.FromMinutes(10);
        await LookAsync();
        Take();
        _hub.SetClient("law", null);
        _hub.SetClient("law", _miller);
        _hub.SetClient("ours", _miller);
        await LookAsync();
        Put("ours", Problem("old", "from before", IncidentState.NeedsYou), Problem("busy", "from before", IncidentState.NeedsYou));
        await LookAsync();
        Put("ours");
        Put("law");
        await LookAsync();
        Assert.That(Take(), Is.Empty, "neither the problem, nor its end, nor that a server is back which they never saw");
        Put("ours", Problem("new", "since then"));
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfMiller("ours: since then")));
    }

    [Test]
    public async Task Another_server_with_the_same_name_begins_anew()
    {
        await LookAsync();
        Put("bikes", Problem("i1", "of the old server"));
        await LookAsync();
        Take();
        Assert.That(_hub.Remove("bikes"), Is.True);
        Assert.That(_hub.Add("bikes", PeerOf("another")), Is.Null);
        _hub.SetClient("bikes", _miller);
        _hub.Put(new Member("bikes", new NoServer(), Peer.Parse(PeerOf("another"))) { Summary = SummaryOf(Problem("j1", "of the new one")), LastSeen = _clock.Now });
        await LookAsync();
        Assert.That(Take(), Is.Empty);
    }

    /// <summary>What happens between two tries for the same message.</summary>
    [TestCase("moved")]
    [TestCase("taken away")]
    [TestCase("removed from the hub")]
    [TestCase("another server with its name")]
    [TestCase("person removed")]
    [TestCase("client removed")]
    [TestCase("switched off")]
    [TestCase("passkey removed")]
    [TestCase("new invitation")]
    [TestCase("nothing")]
    public async Task A_message_that_waits_is_sent_only_if_it_is_still_for_this_person(string what)
    {
        await LookAsync();
        var isDone = 0;
        void Do()
        {
            if (Interlocked.Exchange(ref isDone, 1) == 1) return;
            switch (what)
            {
                case "moved":
                    _hub.SetClient("bikes", null);
                    _hub.SetClient("bikes", _jones);
                    break;
                case "taken away": _hub.SetClient("bikes", null); break;
                case "removed from the hub": _hub.Remove("bikes"); break;
                case "another server with its name":
                    _hub.Remove("bikes");
                    _hub.Add("bikes", PeerOf("another"));
                    _hub.SetClient("bikes", _miller);
                    break;
                case "person removed":
                    _book.Remove(_mia.Id);
                    _book.Remove(_max.Id);
                    break;
                case "client removed":
                    foreach (var client in _clients.All.Where(c => c.Id == _miller.Id).ToList()) _clients.Remove(client.Id);
                    break;
                case "switched off":
                    _book.SetMail(_max.Id, false);
                    _book.SetEmail(_mia.Id, "");
                    _book.RemoveDevice(_mia.Id, _mia.Passkeys[0].Devices[0].Address.Endpoint);
                    break;
                case "passkey removed":
                    _book.SetMail(_mia.Id, false);
                    _book.SetMail(_max.Id, false);
                    AddPasskey(_mia);
                    _book.RemovePasskey(_mia.Id, _mia.Passkeys[0].Id);
                    break;
                case "new invitation":
                    _book.SetMail(_max.Id, false);
                    _book.SetMail(_mia.Id, false);
                    _book.Invite(_mia.Id);
                    break;
            }
        }

        // Every way is refused until the change is made.
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        async Task<bool> WaitAsync()
        {
            if (isDone == 1) return false;
            if (Interlocked.Increment(ref asked) == 3)
            {
                try
                {
                    Do();
                }
                finally
                {
                    changed.SetResult();
                }
            }

            await changed.Task;
            return true;
        }

        _mail.Answer = async _ => await WaitAsync() ? "451 later" : null;
        _push.Answer = async _ => await WaitAsync() ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created;
        Put("bikes", Problem("i1", "secret of Miller"));
        await LookAsync();
        Assert.That(asked, Is.EqualTo(3));
        Assert.That(Take(), Is.EqualTo(what == "nothing" ? OfMiller("bikes: secret of Miller") : []));
    }

    [Test]
    public async Task Alerts_of_a_browser_end_with_its_passkey_a_new_invitation_and_the_next_person_who_uses_it()
    {
        await LookAsync();
        async Task<int> PushesAsync(string id)
        {
            Put("bikes", Problem(id, "x"));
            await LookAsync();
            return Take().Count(t => t.Contains("mia push", StringComparison.Ordinal));
        }

        Assert.That(await PushesAsync("a"), Is.EqualTo(1));
        AddPasskey(_mia);
        _book.RemovePasskey(_mia.Id, _mia.Passkeys[0].Id);
        Assert.That(await PushesAsync("b"), Is.Zero);

        var nora = Join("nora", _miller, "", withBrowser: true);
        _book.Invite(nora.Id);
        Assert.That(_book.Find(nora.Id)!.Passkeys, Is.Empty);
        Put("bikes", Problem("c", "x"));
        await LookAsync();
        Assert.That(Take(), Has.None.Contains("nora"));

        // Somebody of the other client signs in on the same computer.
        var browser = _jo.Passkeys[0].Devices[0].Address;
        Assert.That(_book.AddDevice(_max.Id, _max.Stamp, _max.Passkeys[0].Id, browser), Is.Not.Null);
        Assert.That((_book.Find(_jo.Id)!.Passkeys[0].Devices.Count, _book.Find(_max.Id)!.Passkeys[0].Devices.Count), Is.EqualTo((0, 1)));

        // A sign-in that ended, or a passkey of somebody else, adds nothing.
        Assert.That(_book.AddDevice(_max.Id, "old", _max.Passkeys[0].Id, _push.Browser("max")), Is.Null);
        Assert.That(_book.AddDevice(_max.Id, _max.Stamp, _jo.Passkeys[0].Id, _push.Browser("max")), Is.Null);
        for (var i = 1; i < AccountBook.MostDevices; i++) _book.AddDevice(_max.Id, _max.Stamp, _max.Passkeys[0].Id, _push.Browser("max"));
        Assert.Throws<RejectedException>(() => _book.AddDevice(_max.Id, _max.Stamp, _max.Passkeys[0].Id, _push.Browser("max")));
        Assert.That(_book.AddDevice(_max.Id, _max.Stamp, _max.Passkeys[0].Id, browser), Is.Not.Null, "one that is there already");
    }

    [Test]
    public async Task A_browser_that_is_gone_is_forgotten()
    {
        await LookAsync();
        _push.Answer = of => Task.FromResult(of == "mia" ? HttpStatusCode.Gone : HttpStatusCode.Created);
        Put("bikes", Problem("i1", "x"));
        await LookAsync();
        Assert.That(_book.Find(_mia.Id)!.Passkeys.Single().Devices, Is.Empty);
    }

    [Test]
    public async Task A_connection_that_comes_and_goes_floods_nobody()
    {
        await LookAsync();
        for (var i = 0; i < 6; i++)
        {
            Lose("bikes");
            _clock.Now += TimeSpan.FromMinutes(4);
            await LookAsync();
            Put("bikes");
            await LookAsync();
        }

        Assert.That(Take(), Has.Count.EqualTo(6), "one time offline and back, for three receivers");

        // If it stays away, they hear of it when the pause is over.
        Lose("bikes");
        for (var i = 0; i < 10; i++)
        {
            _clock.Now += TimeSpan.FromMinutes(4);
            await LookAsync();
        }

        Assert.That(Take(), Is.EqualTo(OfMiller("bikes is offline")));
    }

    [Test]
    public async Task After_twenty_messages_in_an_hour_one_more_says_so()
    {
        await LookAsync();
        // Together, and one after the other.
        Put("bikes", [.. Enumerable.Range(0, 15).Select(i => Problem($"i{i}", "many"))]);
        await LookAsync();
        for (var i = 15; i < 30; i++)
        {
            Put("bikes", [.. Enumerable.Range(0, i + 1).Select(n => Problem($"i{n}", "many"))]);
            await LookAsync();
        }

        var got = Take();
        foreach (var way in new[] { "max mail", "mia mail", "mia push" })
            Assert.That((got.Count(g => g == $"{way}: bikes: many"), got.Count(g => g == $"{way}: There is more on the page")), Is.EqualTo((20, 1)), way);

        // The other client is not concerned.
        Put("law", Problem("j1", "one"));
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfJones("law: one")));
        _clock.Now += TimeSpan.FromHours(1);
        Put("bikes", [.. Enumerable.Range(0, 31).Select(n => Problem($"i{n}", "many"))]);
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(OfMiller("bikes: many")));
    }

    [Test]
    public async Task A_mailbox_that_does_not_answer_holds_up_nobody_else()
    {
        await LookAsync();
        var release = new TaskCompletionSource();
        _mail.Answer = async to =>
        {
            if (to != "max@example.com") return null;
            await release.Task;
            return "550 no such mailbox secret-of-the-mail-server";
        };
        Put("bikes", Problem("i1", "down"));
        Put("law", Problem("j1", "down"));
        _alerts.Look();
        for (var i = 0; i < 600 && _mail.Mails.Count + _push.Texts.Count < 4; i++) await Task.Delay(20);
        Assert.That(Take(), Is.EqualTo(OfJones("law: down").Concat(["mia mail: bikes: down", "mia push: bikes: down"])));
        release.SetResult();
        await _alerts.WhenSentAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That(Take(), Is.Empty);

        // Only the administrator learns why.
        Assert.That((_alerts.ProblemOf(_max.Id), _alerts.ProblemOf(_mia.Id)), Is.EqualTo((_alerts.ProblemOf(_max.Id), "")));
        Assert.That(_alerts.ProblemOf(_max.Id), Does.Contain("secret-of-the-mail-server"));
        Assert.That(await _alerts.TestAsync(_max.Id, default), Does.StartWith("The e-mail was not sent.").And.Not.Contain("secret"));
    }

    [Test]
    public async Task What_waited_for_a_mail_server_does_not_arrive_all_at_once()
    {
        await LookAsync();
        var release = new TaskCompletionSource();
        _mail.Answer = async _ =>
        {
            await release.Task;
            return null;
        };
        for (var i = 0; i < 3; i++)
        {
            Put("bikes", [.. Enumerable.Range(0, (i + 1) * 15).Select(n => Problem($"i{n}", "many"))]);
            _alerts.Look();
            _clock.Now += TimeSpan.FromHours(2);
        }

        release.SetResult();
        await _alerts.WhenSentAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That(Take().Count(t => t.StartsWith("max mail", StringComparison.Ordinal)), Is.EqualTo(21));
    }

    [Test]
    public async Task A_title_cannot_write_into_the_head_of_a_mail()
    {
        await LookAsync();
        Put("bikes", Problem("i1", $"x\r\nBcc: all@example.com\r\n\r\nHello\u2028\u202E\0{new string('y', 5000)}"));
        await LookAsync();
        var mail = _mail.Mails.Single(m => m.To == "max@example.com");
        Assert.That(mail.Subject, Does.StartWith("bikes: x Bcc: all@example.com  Hello y").And.Length.LessThan(200));
        Assert.That(mail.Raw.ReplaceLineEndings("\n").Split("\n\n")[0].Split('\n'), Has.None.StartsWith("Bcc").IgnoreCase);
        Assert.That(mail.Raw.Split("RCPT TO").Length, Is.EqualTo(2));
        Assert.That(mail.Body.Split('\n'), Has.Length.EqualTo(9));
    }

    [TestCase("anna@example.com", true)]
    [TestCase("a.b+c_d-e@mail.example.co.uk", true)]
    [TestCase("anna@example.com\r\nBcc: x@example.com", false)]
    [TestCase("anna@example.com\n", false)]
    [TestCase("Anna <anna@example.com>", false)]
    [TestCase("anna@example.com, eve@example.com", false)]
    [TestCase("anna@example.com;eve@example.com", false)]
    [TestCase("\"a b\"@example.com", false)]
    [TestCase("a@b@example.com", false)]
    [TestCase("a..b@example.com", false)]
    [TestCase("anna@localhost", false)]
    [TestCase("anna@[127.0.0.1]", false)]
    [TestCase("anna@127.0.0.1", false)]
    [TestCase("änna@example.com", false)]
    [TestCase("anna", false)]
    public void An_address_is_one_plain_address(string email, bool isGood)
    {
        Assert.That(AccountBook.IsEmail(email), Is.EqualTo(isGood));
        // Around it, spaces and line breaks of somebody who pastes it do no harm.
        if (!isGood && !AccountBook.IsEmail(email.Trim())) Assert.Throws<RejectedException>(() => _book.SetEmail(_mia.Id, email));
        Assert.That(AccountBook.IsEmail($"{new string('a', 65)}@example.com"), Is.False);
    }

    [Test]
    public async Task The_team_has_no_address_here_and_a_new_one_waits_for_the_person()
    {
        Assert.Throws<RejectedException>(() => _book.SetEmail(_book.FindByName("anna")!.Id, "anna@example.com"));
        Assert.Throws<RejectedException>(() => _book.Add("otto", Role.Viewer, "", "otto@example.com"));
        Assert.That(_book.SetMail(_book.FindByName("anna")!.Id, true), Is.Null);
        Assert.That(_book.SetEmail(_max.Id, "other@example.com")!.MailOn, Is.False);
        await LookAsync();
        Put("bikes", Problem("i1", "x"));
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(new[] { "mia mail: bikes: x", "mia push: bikes: x" }));

        // The same after a restart, from the file.
        _book.Dispose();
        _book = new AccountBook(In("accounts.json"), _clock);
        Assert.That((_book.Find(_mia.Id)!.Email, _book.Find(_mia.Id)!.MailOn, _book.Find(_mia.Id)!.Passkeys[0].Devices.Count), Is.EqualTo(("mia@example.com", true, 1)));
    }

    [Test]
    public async Task Without_mail_settings_there_are_notifications_only()
    {
        _settings.Email.Host = "";
        await LookAsync();
        Put("bikes", Problem("i1", "x"));
        await LookAsync();
        Assert.That(Take(), Is.EqualTo(new[] { "mia push: bikes: x" }));
        Assert.ThrowsAsync<RejectedException>(() => _alerts.TestAsync(_max.Id, default));
    }

    [Test]
    public async Task A_test_goes_to_the_person_who_asks_and_only_a_few_times()
    {
        for (var i = 0; i < 3; i++) Assert.That(await _alerts.TestAsync(_mia.Id, default), Is.Null);
        Assert.That(Take(), Is.EqualTo(Enumerable.Repeat("mia mail: This is a test", 3).Concat(Enumerable.Repeat("mia push: This is a test", 3))));
        Assert.ThrowsAsync<RejectedException>(() => _alerts.TestAsync(_mia.Id, default));
        Assert.That(await _alerts.TestAsync(_jo.Id, default), Is.Null);
        Assert.ThrowsAsync<RejectedException>(() => _alerts.TestAsync(_book.FindByName("anna")!.Id, default));
        _clock.Now += TimeSpan.FromMinutes(10);
        Assert.That(await _alerts.TestAsync(_mia.Id, default), Is.Null);
    }
}
