using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Metrics;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Updates;

namespace Quibbon.Tests;

public partial class FleetTests
{
    private const string DashboardToken = "0123456789012345678901234567890123456789";

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private List<IAsyncDisposable> _running = null!;
    private AccountBook? _accounts;
    private ClientBook? _clients;
    private ClientUse? _use;
    private AiKeys? _keys;

    [SetUp]
    public void SetUp() => (_folder, _running, _accounts, _clients, _use, _keys, _lists, _care, _approvals, _clock.Now) = (new TempFolder(), [], null, null, null, null, null, null, "", new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));

    [TearDown]
    public async Task TearDown()
    {
        foreach (var one in _running) await one.DisposeAsync();
        _accounts?.Dispose();
        _folder.Dispose();
    }

    private sealed class Stopper(BackgroundService link) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await link.StopAsync(default);
            link.Dispose();
        }
    }

    private sealed class Announcements : IAnnouncer
    {
        public List<string> Texts { get; } = [];
        public List<bool> Quiet { get; } = [];

        public void Announce(string text, bool quiet = false)
        {
            Texts.Add(text);
            Quiet.Add(quiet);
        }
    }

    /// <summary>A Quibbon that looks after one service, with a folder of its own.</summary>
    private (LocalServer Server, FakeServices Services, Settings Settings) Machine(string name, string service, string access = "view", params Proposal[] waiting)
    {
        var settings = new Settings { Monitor = { Services = [service] }, Harness = { DryRun = false }, Fleet = { Access = access } };
        var services = new FakeServices();
        Directory.CreateDirectory(Path.Combine(_folder.Path, name));
        var audit = new AuditLog(Path.Combine(_folder.Path, name, "audit.jsonl"), _clock);
        var harness = new Harness([new RestartServiceAction(settings, services), new AnyCommandAction(settings.Harness.AnyCommand, new FreeRunner(new FakeRunner()))], settings.Harness, audit, _clock, new ActionModes(Path.Combine(_folder.Path, name, "modes.json")));
        var probes = new ProbeCatalog([new ServiceProbe(settings, services, new FakeRunner())]);
        var store = new IncidentStore(Path.Combine(_folder.Path, name, "incidents.json"));
        if (waiting.Length > 0) store.Add(new Incident("i1", null, "A question", _clock.Now, "x") { State = IncidentState.WaitingForApproval, Proposals = [.. waiting] });
        var desk = new IncidentDesk(store, probes, new FirstChecks(settings), harness, new ScriptedModel(), settings.Llm, [], _clock);
        var latest = new LatestSnapshot();
        latest.Set(new Snapshot(_clock.Now, new MachineMetrics(12, 100, 50, [new DiskUsage("/", 100, 25)], 0, 0), [], []));
        var blocks = new BlockList(new FakeFirewall(), Path.Combine(_folder.Path, name, "blocks.json"), audit, _clock);
        var watched = _canWatch ? new WatchedKeeper(settings, new WatchedList(settings, Path.Combine(_folder.Path, name, "watched.json")), services, _ => Task.FromResult(new FoundHere([service], [], service, [])), (_, _) => { }, (_, _) => Task.FromResult<string?>(null)) : null;
        return (new LocalServer(settings, latest, store, desk, probes, harness, blocks, new AutomationSchedule([], _ => null, _clock), watched: watched, websites: _canWatch ? new WebsiteChecker(new HttpClient()) : null), services, settings);
    }

    /// <summary>Whether what a <see cref="Machine"/> watches can be changed.</summary>
    private bool _canWatch;

    private Hub NewHub(LocalServer? local = null) => new(Path.Combine(_folder.Path, "servers.json"), local, _clock);

    private AccountBook Accounts => _accounts ??= new AccountBook(Path.Combine(_folder.Path, "accounts.json"), _clock);

    private string ClientsPath => Path.Combine(_folder.Path, "clients.json");

    private ClientUse Use => _use ??= new ClientUse(Path.Combine(_folder.Path, "client-use.json"), _clock);

    private AnthropicReceiver Anthropic { get; } = new();
    private AiKeys Keys => _keys ??= new AiKeys(Path.Combine(_folder.Path, "client-ai-keys.json"), "claude-x", 60, new HttpClient(Anthropic, disposeHandler: false), _clock);

    private ClientBook Clients => _clients ??= new ClientBook(ClientsPath, _clock);

    private async Task<string> ServeAsync(Hub hub, LocalServer local, FleetLead lead, ITerminals? terminals = null, ClientAlerts? alerts = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders().AddProvider(new Logged(_logged)).SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddSingleton(hub).AddSingleton(Clients).AddSingleton(Use).AddSingleton(Keys).AddSingleton(local).AddSingleton(lead).AddSingleton(Key("hub")).AddSingleton(new HubSettings { Enabled = true, AcceptCalls = true }).AddSingleton(new Settings { Terminal = { Enabled = terminals is not null, Account = "ops" } })
            .AddSingleton(new StatusPages(Path.Combine(_folder.Path, "status.json"), (_, _) => true, () => [("web1", "shop-intern")], _clock, NullLogger<StatusPages>.Instance))
            .AddSingleton(new Rollout(hub, Path.Combine(_folder.Path, "rollout.json"), [], _clock, NullLogger<Rollout>.Instance));
        if (terminals is not null) builder.Services.AddSingleton(terminals);
        if (_approvals.Length > 0) builder.Services.AddSingleton(Lists).AddSingleton(new ServerCodes(_clock)).AddSingleton(CareFor(hub));
        builder.Services.AddSingleton<IAnnouncer>(_announced).AddSingleton(new AuditLog(Path.Combine(_folder.Path, "requests.jsonl"), _clock));
        builder.Services.AddSingleton(new Weekly(local, hub, true, Path.Combine(_folder.Path, "weekly.json"), [], _clock, NullLogger<Weekly>.Instance));
        DashboardAuth.AddTo(builder.Services, Key("hub").Id, DashboardToken, Accounts);
        if (alerts is not null) builder.Services.AddSingleton(alerts);
        var log = new ClientLog(Path.Combine(_folder.Path, "client-log"), hub, _clock, NullLogger<ClientLog>.Instance);
        hub.Calling = log.Calling;
        builder.Services.AddSingleton(log);
        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        Dashboard.Map(app, DashboardToken);
        await app.StartAsync();
        _running.Add(app);
        return app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    /// <summary>The key of one of the machines in a test.</summary>
    private Identity Key(string name) => Identity.LoadOrCreate(Path.Combine(_folder.Path, $"{name}.pem"));

    private async Task StartAsync(BackgroundService service)
    {
        await service.StartAsync(default);
        _running.Insert(0, new Stopper(service));
    }

    private FleetLink NewLink(string name, LocalServer server, Settings settings) => new(settings.Fleet, Key(name), server, NullLogger<FleetLink>.Instance);

    private Task StartPortAsync(int port, string name, ICallee callee) => StartAsync(new LinkService(new Settings { Port = port }, Key(name), [callee], NullLogger<LinkService>.Instance));

    /// <param name="port">Where the hub takes calls, or 0.</param>
    private async Task StartHubAsync(Hub hub, int port = 0)
    {
        var links = new HubLinks(hub, new HubSettings { Enabled = true, AcceptCalls = port > 0 }, Key("hub"), NullLogger<HubLinks>.Instance);
        await StartAsync(links);
        if (port > 0) await StartPortAsync(port, "hub", links);
    }

    private async Task StartWaitingAsync(string name, LocalServer server, Settings settings)
    {
        var link = NewLink(name, server, settings);
        await StartAsync(link);
        await StartPortAsync(settings.Port, name, link);
    }

    /// <summary>A server that waits for the hub's call.</summary>
    private async Task ConnectAsync(Hub hub, string name, LocalServer server, Settings settings)
    {
        (settings.Fleet.Hub, settings.Port) = (Key("hub").Id, LinkTests.FreePort());
        await StartWaitingAsync(name, server, settings);
        Assert.That(hub.Add(name, $"127.0.0.1:{settings.Port}/{Key(name).Id}"), Is.Null);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++)
        {
            if (i == 200) Assert.Fail("It did not happen within 10 seconds.");
            await Task.Delay(50);
        }
    }

    [Test]
    public async Task A_server_tells_once_when_its_hub_is_away_and_when_it_is_back()
    {
        var (announcements, online, hubIsUp) = (new Announcements(), true, false);
        HubWatch NewWatch(string hub = "h1") => new(new FleetSettings { Hub = hub }, () => hubIsUp ? _clock.Now : null, _ => Task.FromResult(online), new Told(Path.Combine(_folder.Path, "told-hub.json")), [announcements], _clock, NullLogger<HubWatch>.Instance);
        async Task Pass(HubWatch watch, int minutes)
        {
            for (var i = 0; i < minutes * 2; i++)
            {
                _clock.Now += TimeSpan.FromSeconds(30);
                await watch.LookAsync(default);
            }
        }

        using var first = NewWatch();
        await Pass(first, 30);
        Assert.That(announcements.Texts, Is.Empty, "a hub that never came is not set up yet");

        hubIsUp = true;
        await Pass(first, 1);
        hubIsUp = false;
        await Pass(first, 9);
        Assert.That(announcements.Texts, Is.Empty, "a restart of the hub is no news");
        online = false;
        await Pass(first, 30);
        Assert.That(announcements.Texts, Is.Empty, "without internet access, the hub is not to blame");
        online = true;
        await Pass(first, 60);
        Assert.That(announcements.Texts.Single(), Does.Contain("has not heard from the hub for 10 min"));

        using var restarted = NewWatch();
        await Pass(restarted, 30);
        Assert.That(announcements.Texts, Has.Count.EqualTo(1), "told once, also after a restart");
        hubIsUp = true;
        await Pass(restarted, 1);
        Assert.That(announcements.Texts, Has.Count.EqualTo(2));
        Assert.That(announcements.Texts[1], Does.Contain("connected again"));

        hubIsUp = false;
        _clock.Now += TimeSpan.FromHours(8);
        await Pass(restarted, 5);
        Assert.That(announcements.Texts, Has.Count.EqualTo(2), "the server was asleep, not the hub");
        await Pass(restarted, 6);
        Assert.That(announcements.Texts, Has.Count.EqualTo(3));

        using var another = NewWatch("h2");
        await Pass(another, 30);
        Assert.That(announcements.Texts, Has.Count.EqualTo(3), "another hub starts anew");
    }

    [Test]
    public async Task A_server_knows_when_its_hub_last_asked()
    {
        var (server, _, settings) = Machine("web", "nginx");
        (settings.Fleet.Hub, settings.Port) = (Key("hub").Id, LinkTests.FreePort());
        var link = NewLink("web", server, settings);
        await StartAsync(link);
        await StartPortAsync(settings.Port, "web", link);
        Assert.That(link.LastHeard, Is.Null);

        var hub = NewHub();
        await StartHubAsync(hub);
        Assert.That(hub.Add("web", $"127.0.0.1:{settings.Port}/{Key("web").Id}"), Is.Null);
        await UntilAsync(() => hub.Members.First(m => m.Name == "web").Server is RemoteServer { IsConnected: true });
        await hub.Members.First(m => m.Name == "web").Server.CallAsync(new ServerRequest(ServerOperation.Summary), default);
        Assert.That(link.LastHeard, Is.EqualTo(DateTimeOffset.UtcNow).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task The_dashboard_says_why_nothing_can_be_blocked()
    {
        var settings = new Settings();
        var firewall = new FakeFirewall();
        Assert.That(LocalServer.WhyNotBlocking(settings, firewall), Does.StartWith("Blocking is switched off").And.Not.Contain("install"));
        firewall.IsMissing = true;
        Assert.That(LocalServer.WhyNotBlocking(settings, firewall), Does.Contain(OperatingSystem.IsWindows() ? "first switch on Windows Firewall" : "first install iptables"));
        settings.Harness.Firewall.Enabled = true;
        Assert.That(LocalServer.WhyNotBlocking(settings, firewall), Is.EqualTo("not installed"));
        firewall.IsMissing = false;
        Assert.That(LocalServer.WhyNotBlocking(settings, firewall), Is.Null);

        var state = (await Machine("web", "nginx").Server.CallAsync(new ServerRequest(ServerOperation.State), default)).Read<System.Text.Json.Nodes.JsonObject>()!;
        Assert.That((string?)state["blockingProblem"], Does.StartWith("Blocking is switched off"));
        Assert.That((bool?)state["isBlockingBroken"], Is.False);
    }

    [Test]
    public async Task The_filters_get_all_problems_with_what_they_are_about()
    {
        Directory.CreateDirectory(Path.Combine(_folder.Path, "web"));
        var store = new IncidentStore(Path.Combine(_folder.Path, "web", "incidents.json"));
        Incident Of(string id, string? key, int days) => new Incident(id, key, id, _clock.Now.AddDays(-days), "x") { State = IncidentState.Resolved, ResolvedAt = _clock.Now.AddDays(-days) };
        for (var i = 0; i < 60; i++) store.Add(Of($"p{i}", "service:nginx", 1));
        store.Add(Of("network", "attack:203.0.113.0/24", 20).With(new Entry(_clock.Now, EntryKind.Problem, "network", "The busiest: 203.0.113.7.")));
        store.Add(Of("hidden", "disk:/", 21) with { IsHidden = true });

        var server = Machine("web", "nginx").Server;
        var state = (await server.CallAsync(new ServerRequest(ServerOperation.State), default)).Read<System.Text.Json.Nodes.JsonObject>();
        Assert.That(((bool?)state["hasAllIncidents"], state["incidents"]!.AsArray().Count, (string?)state["incidents"]![0]!["topic"], (string?)state["incidents"]![0]!["details"]), Is.EqualTo((true, 50, "services", (string?)null)));
        var all = (await server.CallAsync(new ServerRequest(ServerOperation.Incidents), default)).Read<System.Text.Json.Nodes.JsonArray>();
        Assert.That((all.Count, (string?)all[^1]!["id"], (string?)all[^1]!["topic"], (string?)all[^1]!["details"]), Is.EqualTo((61, "network", "attacks", "The busiest: 203.0.113.7.")));
        Assert.That(new[] { null, "watch:backup:db", "website-down:x", "something" }.Select(AlertSwitches.TopicOf), Is.EqualTo(new[] { "questions", "backups", "websites", "other" }));
    }

    private HubService Watch(Hub hub, Announcements announcements) => new(hub, new HubSettings { Enabled = true }, [announcements], new Told(Path.Combine(_folder.Path, "told.json")), _clock, NullLogger<HubService>.Instance);

    [Test]
    public void A_server_is_added_once_and_stays_until_it_is_removed()
    {
        var hub = NewHub();
        var (id, other) = (new string('a', 64), new string('b', 64));

        Assert.That(hub.Add("web1", $"web1.example.com/{id}"), Is.Null);
        Assert.That(new[] { hub.Add("web1", other), hub.Add("local", other), hub.Add("fleet", other), hub.Add("../x", other), hub.Add("", other), hub.Add("web2", id), hub.Add("web2", "x"), hub.Add("web2", other[1..]) }, Has.None.Null);
        Assert.That(NewHub().FindById(id)?.Peer?.ToString(), Is.EqualTo($"web1.example.com:5089/{id}"), "after a restart");
        Assert.That(hub.Remove("web1"), Is.True);
        Assert.That(hub.FindById(id), Is.Null);
        Assert.That(NewHub().FindById(id), Is.Null, "after a restart");
    }

    [Test]
    public async Task A_server_can_call_the_hub_and_is_cut_off_when_it_is_removed()
    {
        var (web, _, settings) = Machine("web1", "nginx");
        var hub = NewHub();
        var port = LinkTests.FreePort();
        settings.Fleet.Hub = $"127.0.0.1:{port}/{Key("hub").Id}";
        await StartHubAsync(hub, port);
        await StartAsync(NewLink("web1", web, settings));
        await Task.Delay(300);
        Assert.That(hub.Add("web1", Key("web1").Id), Is.Null);
        var member = hub.Find("web1")!;
        await UntilAsync(() => ((RemoteServer)member.Server).IsConnected);
        Assert.That((await member.Server.CallAsync(new ServerRequest(ServerOperation.Summary), default)).Read<ServerSummary>().Version, Is.EqualTo(LocalServer.Version));

        hub.Remove("web1");
        await UntilAsync(() => !((RemoteServer)member.Server).IsConnected);
        Assert.That(() => LinkCaller.CallAsync(Peer.Parse(settings.Fleet.Hub)!, Key("web1"), test: true, default), Throws.InstanceOf<LinkException>().With.Message.Contains("refused the key"));
    }

    [Test]
    public async Task Automations_and_messages_can_be_changed_on_a_dashboard_and_by_a_hub_that_may()
    {
        async Task<int> Ask(FleetLink link, ServerOperation operation, string name, string text = "") => (await link.HandleAsync(new ServerRequest(operation, name) { Text = text }, default)).Status;
        const string Task = """{"name":"Look","task":"Look at x.","everyMinutes":60,"mayAct":true}""";
        var (view, _, viewing) = Machine("web1", "nginx");
        using (var link = NewLink("web1", view, viewing))
            foreach (var operation in new[] { ServerOperation.SaveAutomation, ServerOperation.DeleteAutomation, ServerOperation.PauseAutomation, ServerOperation.SwitchAlerts })
                Assert.That(await Ask(link, operation, "", Task), Is.EqualTo(403), $"{operation}");

        var (web, _, managing) = Machine("web2", "nginx", "manage");
        using var other = NewLink("web2", web, managing);
        foreach (var bad in new[] { "", "null", "[]", "{", """{"name":"x"}""", """{"name":"x","task":null,"at":"07:00"}""", """{"name":"x","task":"x","at":"25:00"}""", """{"name":"x","task":"x","everyMinutes":1}""", """{"name":"x","task":"x","at":"07:00","days":[null]}""" })
            Assert.That(await Ask(other, ServerOperation.SaveAutomation, "", bad), Is.EqualTo(400), bad);
        Assert.That(await Ask(other, ServerOperation.SaveAutomation, "", Task), Is.EqualTo(204));
        Assert.That(await Ask(other, ServerOperation.PauseAutomation, "Look", "on"), Is.EqualTo(204));
        Assert.That((await web.CallAsync(new ServerRequest(ServerOperation.State), default)).Json, Does.Contain("\"isPaused\":true").And.Contain("\"readable\":{\"logs\":[],\"services\":[\"nginx\"]}").And.Contain("\"aiProblem\":\"No AI"));
        Assert.That(await Ask(other, ServerOperation.DeleteAutomation, "Look"), Is.EqualTo(204));
        Assert.That((await Ask(other, ServerOperation.SwitchAlerts, "load", "off"), await Ask(other, ServerOperation.SwitchAlerts, "nothing", "off"), await Ask(other, ServerOperation.SwitchAlerts, "load", "x")), Is.EqualTo((204, 404, 400)));
    }

    [Test]
    public void The_cpu_trend_is_short_and_keeps_the_order()
    {
        var latest = new LatestSnapshot();
        Assert.That(latest.CpuTrend(40), Is.Empty);
        for (var i = 0; i < 100; i++) latest.Set(new Snapshot(_clock.Now, new MachineMetrics(i, 100, 50, [], 0, 0), [], []));
        var trend = latest.CpuTrend(40);
        Assert.That(trend, Has.Count.EqualTo(34).And.Ordered);
        Assert.That((trend[0], trend[^1]), Is.EqualTo((1, 99)));
    }

    [Test]
    public async Task Any_command_is_closed_to_the_hub_unless_the_server_opens_it()
    {
        var (command, restart) = (Args.Of(("command", "true")), Args.Of(("service", "nginx")));
        var (web, services, settings) = Machine("web1", "nginx", "manage", new Proposal("p1", "run_command", command, "r", "x", ""), new Proposal("p2", "restart_service", restart, "r", "x", ""));
        using var link = NewLink("web1", web, settings);
        async Task<int> Ask(ServerOperation operation, string name, string proposal = "") => (await link.HandleAsync(new ServerRequest(operation, name) { Proposal = proposal, Arguments = command, Text = "x" }, default)).Status;

        Assert.That(web.Summary().Actions.Select(a => a.Name), Is.EqualTo(new[] { "restart_service" }));
        Assert.That((await Ask(ServerOperation.Plan, "run_command"), await Ask(ServerOperation.Execute, "run_command"), await Ask(ServerOperation.Approve, "i1", "p1")), Is.EqualTo((403, 403, 403)));
        Assert.That(await Ask(ServerOperation.Approve, "i1", "p2"), Is.EqualTo(200));
        Assert.That(await Ask(ServerOperation.Decline, "i1", "p1"), Is.EqualTo(204));

        settings.Harness.AnyCommand.AllowFromHub = true;
        Assert.That(await Ask(ServerOperation.Plan, "run_command"), Is.EqualTo(200));
        Assert.That(web.Summary().Actions, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task The_AI_of_the_hub_works_across_servers_within_the_limits_of_each()
    {
        var (local, _, _) = Machine("local", "hubd");
        var (web, webServices, webSettings) = Machine("web1", "nginx", "manage");
        var (db, dbServices, dbSettings) = Machine("db1", "postgres");
        var hub = NewHub(local);
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        const string Restart = """{"step":"diagnosis","check":"none","summary":"nginx hangs.","cause":"","severity":"high","actions":[{"action":"restart_service","reason":"r","arguments":[{"name":"server","value":"SERVER"},{"name":"service","value":"SERVICE"}]}]}""";
        var model = new ScriptedModel(
            """{"step":"check","check":"service","check_arguments":[{"name":"server","value":"db1"},{"name":"service","value":"postgres"}]}""",
            Restart.Replace("SERVER", "db1").Replace("SERVICE", "postgres"),
            Restart.Replace("SERVER", "web1").Replace("SERVICE", "postgres"),
            Restart.Replace("SERVER", "web1").Replace("SERVICE", "nginx"));
        var desk = FleetLead.CreateDesk(hub, store, model, new LlmSettings(), [], _clock);
        var lead = new FleetLead(hub, store, desk, "none");
        await StartHubAsync(hub);
        await ConnectAsync(hub, "web1", web, webSettings);
        await ConnectAsync(hub, "db1", db, dbSettings);
        await UntilAsync(() => hub.Members.All(m => m.Server is not RemoteServer { IsConnected: false }));
        using var watch = Watch(hub, new Announcements());
        await watch.RefreshAsync(default);

        var asked = lead.Ask("Why is the shop slow?");
        await desk.InvestigateAsync(asked.Id, default);

        var incident = store.Find(asked.Id)!;
        Assert.That(model.Requests[0].System, Does.Contain("db1 (").And.Contain("you can look but not act"));
        Assert.That(incident.Entries[1].Text, Does.Contain("== web1").And.Contain("CPU: 12%"));
        Assert.That(incident.Entries.Single(e => e.Title.StartsWith("service(", StringComparison.Ordinal)).Text, Does.Contain("postgres is fine"));
        Assert.That(incident.Entries.Count(e => e.Kind == EntryKind.Rejected), Is.EqualTo(2), "an action on a server that only allows looking, and another server's service");
        Assert.That(incident.Proposals.Single().Preview, Does.StartWith("On web1: Restart the service nginx"));

        var result = await desk.ApproveAsync(asked.Id, incident.Proposals.Single().Id, "ale", default);
        Assert.That(result, Is.EqualTo(new ActionResult(true, "nginx was restarted and is running.")));
        Assert.That(webServices.Restarted, Is.EqualTo(new[] { "nginx" }));
        Assert.That(File.ReadAllText(Path.Combine(_folder.Path, "web1", "audit.jsonl")), Does.Contain("the hub (ale)"));

        // Whatever the hub sends, the server itself decides.
        var forced = new ServerRequest(ServerOperation.Execute, "restart_service") { Arguments = Args.Of(("service", "postgres")), Text = "Restart the service postgres, or start it if it is stopped." };
        Assert.That((await hub.Find("db1")!.Server.CallAsync(forced, default)).Status, Is.EqualTo(403));
        Assert.That((await hub.Find("db1")!.Server.CallAsync(new ServerRequest(ServerOperation.Ask) { Text = "hi" }, default)).Status, Is.EqualTo(403));
        Assert.That(dbServices.Restarted, Is.Empty);
    }

    [Test]
    public async Task The_dashboard_of_the_hub_reaches_every_server_and_nobody_else_gets_in()
    {
        var (local, _, _) = Machine("local", "hubd");
        var (web, _, webSettings) = Machine("web1", "nginx", "manage");
        var hub = NewHub(local);
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        var url = await ServeAsync(hub, local, new FleetLead(hub, store, FleetLead.CreateDesk(hub, store, new ScriptedModel(), new LlmSettings(), [], _clock), "none"));
        await StartHubAsync(hub);
        await ConnectAsync(hub, "web1", web, webSettings);
        await UntilAsync(() => ((RemoteServer)hub.Find("web1")!.Server).IsConnected);
        using var http = new HttpClient { BaseAddress = new Uri(url) };

        foreach (var path in new[] { "/api/servers", "/api/servers/web1/state" })
            Assert.That((await http.GetAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), path);
        Assert.That((await http.PostAsJsonAsync("/api/hub/servers", new { name = "evil", line = new string('a', 64) })).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        // The viewer asks before anybody signed in, and gets the name for an id that it knows, nothing else.
        Assert.That(await http.GetStringAsync($"/api/where/{Key("web1").Id}"), Is.EqualTo("\"web1\""));
        foreach (var unknown in new[] { new string('a', 64), "web1", Key("hub").Id }) Assert.That((await http.GetAsync($"/api/where/{unknown}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), unknown);

        await http.PostAsJsonAsync("/api/login", new { token = DashboardToken });
        var cookies = (await http.PostAsJsonAsync("/api/login", new { token = DashboardToken })).Headers.GetValues("Set-Cookie");
        Assert.That(cookies.Single(), Does.StartWith($"quibbon-{Key("hub").Id[..8]}="), "two dashboards on 127.0.0.1 must not sign each other out");
        Assert.That(await http.GetStringAsync("/"), Does.Contain("<meta name=\"source\" content=\"https://"), "the source code, as the license asks. The dashboard links to it");
        Assert.That(await http.GetStringAsync("/api/servers"), Does.Contain("\"web1\""));
        Assert.That(await http.GetStringAsync("/api/servers/web1/state"), Does.Contain("restart_service"));
        Assert.That(await http.GetStringAsync("/api/servers/fleet/state"), Does.Contain("All servers"));
        Assert.That((await http.PostAsJsonAsync("/api/servers/web1/incidents", new { text = "Why?" })).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await http.GetStringAsync("/api/servers/web1/state"), Does.Contain("Why?"));
        Assert.That(await http.GetStringAsync("/api/servers/local/state"), Does.Not.Contain("Why?"));
        Assert.That((await http.GetAsync("/api/servers/other/state")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        Assert.That(await (await http.PostAsJsonAsync("/api/hub/servers", new { name = "web2", line = Key("web1").Id })).Content.ReadAsStringAsync(), Does.Contain("already here, as web1"));

        await http.PostAsJsonAsync("/api/hub/servers/web1/remove", new { });
        await UntilAsync(() => hub.Find("web1") is null);
        Assert.That((await http.GetAsync("/api/servers/web1/state")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_group_stays_with_its_server_and_the_AI_knows_it()
    {
        var (local, _, _) = Machine("local", "hubd");
        var hub = NewHub(local);
        hub.Add("web1", new string('a', 64));
        Assert.That((hub.SetGroup("web1", "  Miller\n& Sons "), hub.SetGroup(Hub.Local, "Own"), hub.SetGroup("nobody", "Own")), Is.EqualTo((true, true, false)));

        var again = NewHub(local);
        Assert.That((again.GroupOf("web1"), again.GroupOf(Hub.Local)), Is.EqualTo(("Miller & Sons", "Own")));
        var url = await ServeAsync(again, local, new FleetLead(again, new IncidentStore(Path.Combine(_folder.Path, "fleet.json")), FleetLead.CreateDesk(again, new IncidentStore(Path.Combine(_folder.Path, "fleet.json")), new ScriptedModel(), new LlmSettings(), [], _clock), "none"));
        using var http = new HttpClient { BaseAddress = new Uri(url) };
        Assert.That((await http.PostAsJsonAsync("/api/hub/servers/web1/group", new { text = "x" })).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        await http.PostAsJsonAsync("/api/login", new { token = DashboardToken });
        Assert.That((await http.PostAsJsonAsync("/api/hub/servers/web1/group", new { text = "Rossi" })).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await http.PostAsJsonAsync("/api/hub/servers/nobody/group", new { text = "Rossi" })).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await http.GetStringAsync("/api/servers"), Does.Contain("\"group\":\"Rossi\"").And.Contain("\"group\":\"Own\""));

        // A new server with an old name starts without one.
        again.Remove("web1");
        again.Add("web1", new string('b', 64));
        Assert.That((again.GroupOf("web1"), NewHub(local).GroupOf("web1"), again.SetGroup(Hub.Local, ""), again.GroupOf(Hub.Local)), Is.EqualTo(("", "", true, "")));
    }

    [Test]
    public async Task Customers_see_their_page_without_signing_in_and_only_the_owner_makes_one()
    {
        var (local, _, _) = Machine("local", "hubd");
        var hub = NewHub(local);
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        var url = await ServeAsync(hub, local, new FleetLead(hub, store, FleetLead.CreateDesk(hub, store, new ScriptedModel(), new LlmSettings(), [], _clock), "none"));
        using HttpClient owner = new() { BaseAddress = new Uri(url) }, visitor = new() { BaseAddress = new Uri(url) };
        var page = new { title = "Shop", note = "", sites = new[] { new { server = "web1", site = "shop-intern", label = "Online shop" } } };
        foreach (var path in new[] { "/api/status", "/api/status/x", "/api/status/x/remove" })
            Assert.That((await visitor.PostAsJsonAsync(path, page)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), path);
        Assert.That((await visitor.GetAsync("/api/status")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        await owner.PostAsJsonAsync("/api/login", new { token = DashboardToken });
        Assert.That((await owner.PostAsJsonAsync("/api/status", page with { title = "" })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var id = (string)(await (await owner.PostAsJsonAsync("/api/status", page)).Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonNode>())!["id"]!;
        Assert.That(await owner.GetStringAsync("/api/status"), Does.Contain(id).And.Contain("shop-intern").And.Contain("\"address\":\"\""));

        var seen = await visitor.GetAsync($"/status/{id}");
        Assert.That(await seen.Content.ReadAsStringAsync(), Does.Contain("Online shop").And.Not.Contain("shop-intern"));
        Assert.That((seen.Headers.GetValues("X-Robots-Tag").Single(), seen.Content.Headers.ContentType!.MediaType), Is.EqualTo(("noindex, nofollow", "text/html")));
        Assert.That(seen.Headers.GetValues("Content-Security-Policy").Single(), Does.StartWith("default-src 'none'"));
        Assert.That(await visitor.GetStringAsync("/status/page.css"), Does.Contain(".days"));
        Assert.That((await visitor.GetAsync("/status/other")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        Assert.That((await owner.PostAsJsonAsync($"/api/status/{id}/remove", new { })).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await visitor.GetAsync($"/status/{id}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_restart_of_the_hub_does_not_tell_open_problems_again()
    {
        var (local, _, _) = Machine("local", "hubd");
        var (web, _, webSettings) = Machine("web1", "nginx", "view", new Proposal("p1", "restart_service", Args.Of(("service", "nginx")), "r", "x", ""));
        var hub = NewHub(local);
        await StartHubAsync(hub);
        await ConnectAsync(hub, "web1", web, webSettings);
        await UntilAsync(() => ((RemoteServer)hub.Find("web1")!.Server).IsConnected);
        var announcements = new Announcements();
        for (var start = 0; start < 3; start++)
        {
            using var watch = Watch(hub, announcements);
            await watch.RefreshAsync(default);
            await watch.RefreshAsync(default);
        }

        Assert.That(announcements.Texts.Single(), Does.Contain("web1: A question"));
    }

    [Test]
    public async Task The_attacks_of_a_day_come_as_one_message_in_the_morning()
    {
        var settings = new Settings();
        var store = new IncidentStore(Path.Combine(_folder.Path, "attacks.json"));
        store.Add(new Incident("a", "attack:203.0.113.9", "Possible attack from 203.0.113.9: password guessing", DateTimeOffset.UtcNow.AddMinutes(-5), "x") { State = IncidentState.NeedsYou });
        var harness = new Harness([], settings.Harness, new AuditLog(Path.Combine(_folder.Path, "a.jsonl"), _clock), _clock);
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(settings), harness, new ScriptedModel(), settings.Llm, [], _clock);
        var blocks = new BlockList(new FakeFirewall(), Path.Combine(_folder.Path, "b.json"), new AuditLog(Path.Combine(_folder.Path, "a.jsonl"), _clock), _clock);
        var server = new LocalServer(settings, new LatestSnapshot(), store, desk, new ProbeCatalog([]), harness, blocks, new AutomationSchedule([], _ => null, _clock));
        var announcements = new Announcements();
        AttackDigest New() => new(server, null, new Told(Path.Combine(_folder.Path, "digest.json")), [announcements], _clock, NullLogger<AttackDigest>.Instance);
        var midnight = _clock.Now - TimeZoneInfo.ConvertTime(_clock.Now, _clock.LocalTimeZone).TimeOfDay;

        foreach (var (hours, messages) in new[] { (12.0, 0), (31.9, 0), (32.1, 1), (40, 1), (55.9, 1), (56.1, 2) })
        {
            _clock.Now = midnight.AddHours(hours);
            using var digest = New(); // Also after a restart.
            await digest.LookAsync(default);
            Assert.That(announcements.Texts, Has.Count.EqualTo(messages), $"after {hours} hours");
        }

        Assert.That(announcements.Texts[0], Does.Contain("1 attacker. 1 guessed passwords. None was blocked, 1 still open"));
        Assert.That(announcements.Quiet, Is.All.True);
    }

    [Test]
    public async Task A_server_that_is_gone_is_told_once_and_so_is_its_return()
    {
        var (local, _, _) = Machine("local", "hubd");
        var (web, _, webSettings) = Machine("web1", "nginx");
        var hub = NewHub(local);
        hub.Add("never-set-up", new string('a', 64));
        await StartHubAsync(hub);
        await ConnectAsync(hub, "web1", web, webSettings);
        var remote = (RemoteServer)hub.Find("web1")!.Server;
        await UntilAsync(() => remote.IsConnected);
        var announcements = new Announcements();
        using var watch = Watch(hub, announcements);
        await watch.RefreshAsync(default);

        // The port and the link behind it.
        foreach (var one in _running.Take(2).ToList()) await one.DisposeAsync();
        _running.RemoveRange(0, 2);
        await UntilAsync(() => !remote.IsConnected);
        Assert.That((await remote.CallAsync(new ServerRequest(ServerOperation.State), default)).Status, Is.EqualTo(ServerResponse.NotConnected));
        await watch.RefreshAsync(default);
        Assert.That(announcements.Texts, Is.Empty, "a short break is normal");
        _clock.Now += TimeSpan.FromMinutes(4);
        await watch.RefreshAsync(default);
        await watch.RefreshAsync(default);
        Assert.That(announcements.Texts.Single(), Does.Contain("web1 has not been connected"));

        await StartWaitingAsync("web1", web, webSettings);
        await UntilAsync(() => remote.IsConnected);
        await watch.RefreshAsync(default);
        Assert.That(announcements.Texts, Has.Count.EqualTo(2).And.Some.Contain("web1 is connected again"));
    }

    [Test]
    public async Task The_hub_passes_on_each_report_once_also_what_it_missed()
    {
        var (local, _, _) = Machine("local", "hubd");
        var hub = NewHub(local);
        Assert.That(hub.Add("web1", new string('a', 64)), Is.Null);
        var member = hub.Find("web1")!;
        AutomationReport Report(string text, bool isFine = true) => new("Nightly", _clock.Now, text, isFine);
        ServerSummary Summary(params AutomationReport[] reports) => new("web1", "Linux", true, 0, 0, 0, "", false, false, [], [], []) { Version = LocalServer.Version, Reports = reports };

        var old = Report("from before there was a hub");
        _clock.Now += TimeSpan.FromHours(1);
        var heard = new Announcements();
        AutomationReport first;
        using (var watch = Watch(hub, heard))
        {
            _clock.Now += TimeSpan.FromMinutes(1);
            first = Report("all is fine");
            member.Summary = Summary(first, old);
            await watch.RefreshAsync(default);
            await watch.RefreshAsync(default);
        }

        Assert.That(heard.Texts, Is.EqualTo(new[] { "🟢 web1: Nightly\nall is fine" }));
        Assert.That(heard.Quiet, Is.EqualTo(new[] { true }));

        // Written while the hub was off.
        _clock.Now += TimeSpan.FromDays(1);
        var second = Report("look at this", isFine: false);
        _clock.Now += TimeSpan.FromHours(1);
        member.Summary = Summary(second, first, old) with { UpdateNotice = "misses security fixes", Version = "0.0.1" };
        var later = new Announcements();
        using var again = Watch(hub, later);
        await again.RefreshAsync(default);
        await again.RefreshAsync(default);
        Assert.That(later.Texts, Is.EqualTo(new[] { "🟠 web1: Nightly\nlook at this", "🟠 web1: misses security fixes" }));
        Assert.That(later.Quiet, Has.None.True);

        _clock.Now += TimeSpan.FromHours(2);
        await again.RefreshAsync(default);
        await again.RefreshAsync(default);
        Assert.That(later.Texts, Has.Count.EqualTo(3).And.Some.Contain("still runs Quibbon 0.0.1"));

        member.Summary = Summary(Report("not for the hub")) with { AlertsItself = true };
        await again.RefreshAsync(default);
        Assert.That(later.Texts, Has.Count.EqualTo(3), "it has its own Telegram");
    }

    [Test]
    public void The_same_check_of_several_servers_becomes_one()
    {
        Offer Service(params string[] names) => new("service", "The state", [new Parameter("service", "The service", names)]);
        var merged = FleetOffers.Merge([("web1", [Service("nginx")]), ("db1", [Service("postgres"), new Offer("read_log", "A log", [])])]);

        Assert.That(merged.Select(o => o.Name), Is.EqualTo(new[] { "service", "read_log" }));
        Assert.That(merged[0].Parameters[0].Choices, Is.EqualTo(new[] { "web1", "db1" }));
        Assert.That(merged[0].Parameters[1].Description, Does.Contain("on web1: nginx; on db1: postgres"));
        Assert.That(merged[1].Parameters[0].Choices, Is.EqualTo(new[] { "db1" }));
    }
}
