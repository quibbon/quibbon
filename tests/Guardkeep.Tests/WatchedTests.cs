using System.Net;
using System.Text.Json;
using Guardkeep.Actions;
using Guardkeep.Fleet;
using Guardkeep.Incidents;
using Guardkeep.Metrics;
using Guardkeep.Platform;
using Guardkeep.Probes;
using Guardkeep.Rules;
using Guardkeep.Watches;
using Microsoft.Extensions.Logging.Abstractions;

namespace Guardkeep.Tests;

public class WatchedTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private Settings _settings = null!;
    private Services _services = null!;
    private WatchedList _list = null!;
    private WatchedKeeper _keeper = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _services = new Services();
        Start(new Settings
        {
            Monitor = { Services = ["nginx", "docker:db"], Websites = [new WebsiteSettings { Name = "main", Url = "https://main.example.com/", Service = "nginx", Log = "nginx-access" }] },
            Harness = { DryRun = false, Modes = { ["restart_service"] = "auto" } },
        });
    }

    [TearDown]
    public void TearDown()
    {
        _keeper.Dispose();
        _folder.Dispose();
    }

    private void Start(Settings settings)
    {
        _settings = settings;
        _list = new WatchedList(settings, Path.Combine(_folder.Path, "watched.json"));
        _keeper = new WatchedKeeper(settings, _list, _services, _ => Task.FromResult(new FoundHere(["nginx", "redis"], ["main.example.com", "shop.example.com", "old.example.com"], "nginx", [])), (_, _) => { });
    }

    /// <summary>Knows what runs and what does not.</summary>
    private sealed class Services : IServiceManager
    {
        public Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation) =>
            Task.FromResult(service switch { "gone" => ServiceState.NotFound, "sleepy" => ServiceState.Stopped, _ => ServiceState.Running });

        public Task<string> DescribeAsync(string service, CancellationToken cancellation) => Task.FromResult("");
        public Task RestartAsync(string service, CancellationToken cancellation) => Task.CompletedTask;
        public Task StopAsync(string service, CancellationToken cancellation) => Task.CompletedTask;
    }

    private sealed class Web : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(request.RequestUri!.Host.StartsWith("old", StringComparison.Ordinal) ? HttpStatusCode.BadGateway : HttpStatusCode.OK));
    }

    private sealed class Announcements : IAnnouncer
    {
        public List<string> Texts { get; } = [];
        public void Announce(string text, bool quiet = false) => Texts.Add(text);
    }

    private Task<WatchedAnswer> Change(WatchedChange change) => _keeper.ChangeAsync(change, "ale", default);

    private static WatchedChange Site(string name, string url, string service = "") => new() { Websites = [new WatchedSite(name, url, Service: service)] };

    [Test]
    public async Task What_is_added_counts_at_once_and_after_a_restart()
    {
        var before = _settings.Monitor.Services;
        var changes = 0;
        _list.Changed += () => changes++;

        await Change(new WatchedChange { Services = ["redis"], Websites = [new WatchedSite("shop", "https://shop.example.com/", Service: "nginx")] });

        Assert.That(_settings.Monitor.Services, Is.EqualTo(new[] { "nginx", "docker:db", "redis" }));
        Assert.That(before, Has.Count.EqualTo(2), "somebody may be reading the old list");
        Assert.That(_settings.Monitor.Websites[1], Has.Property("Name").EqualTo("shop").And.Property("Log").EqualTo("nginx-access"));
        Assert.That(changes, Is.EqualTo(1));

        _keeper.Dispose();
        Start(new Settings { Monitor = { Services = ["nginx"] } });
        Assert.That(_settings.Monitor.Services, Is.EqualTo(new[] { "nginx", "redis" }));
        Assert.That(_settings.Monitor.IsAddedService("redis"), Is.True);
        Assert.That(_settings.Monitor.IsAddedService("nginx"), Is.False);
    }

    [Test]
    public async Task What_the_settings_file_names_can_be_left_out_and_taken_back()
    {
        await Change(new WatchedChange { Remove = ["service:nginx", "website:main"] });
        Assert.That(_settings.Monitor.Services, Is.EqualTo(new[] { "docker:db" }));
        Assert.That(_settings.Monitor.Websites, Is.Empty);

        await Change(new WatchedChange { Restore = ["website:main"], Services = ["nginx"] });
        Assert.That(_settings.Monitor.Services, Is.EqualTo(new[] { "nginx", "docker:db" }));
        Assert.That(_settings.Monitor.Websites.Single().Name, Is.EqualTo("main"));
        // It is the one of the file again, with all its rights.
        Assert.That(_settings.Monitor.IsAddedService("nginx"), Is.False);
        Assert.That(_list.Choices.Off, Is.Empty);
    }

    [Test]
    public void The_keeper_refuses_what_is_not_allowed()
    {
        WatchedChange[] wrong =
        [
            new() { Services = ["--now"] }, new() { Services = ["../etc"] }, new() { Services = ["gone"] }, new() { Services = ["guardkeep"] }, new() { Services = ["guardkeep-helper"] },
            new() { Services = [null!] }, new() { Remove = ["service:redis"] }, new() { Remove = ["nginx"] }, new() { Services = null! },
            Site("x", "file:///etc/shadow"), Site("x", "https://me:secret@example.com/"), Site("x", "example.com"), Site("", "https://example.com/"), Site("a\nb", "https://example.com/"),
            Site("Main", "https://example.com/"), Site("x", "https://example.com/", "redis"), Site(new string('x', 61), "https://example.com/"),
            new() { Services = [.. Enumerable.Range(0, 201).Select(i => $"s{i}")] },
        ];
        foreach (var change in wrong) Assert.That(() => Change(change with { Anyway = true }), Throws.TypeOf<RejectedException>(), JsonSerializer.Serialize(change));
        Assert.That(_settings.Monitor.Services, Has.Count.EqualTo(2));
        Assert.That(File.Exists(Path.Combine(_folder.Path, "watched.json")), Is.False);
    }

    [Test]
    public async Task What_does_not_run_is_added_only_when_it_is_wanted_anyway()
    {
        Assert.That((await Change(new WatchedChange { Services = ["sleepy"] })).Doubts.Single(), Does.Contain("not running"));
        Assert.That(_settings.Monitor.Services, Does.Not.Contain("sleepy"));
        await Change(new WatchedChange { Services = ["sleepy"], Anyway = true });
        Assert.That(_settings.Monitor.Services, Does.Contain("sleepy"));
    }

    [Test]
    public async Task The_settings_file_can_forbid_it()
    {
        await Change(new WatchedChange { Services = ["redis"] });
        _keeper.Dispose();
        Start(new Settings { Monitor = { Services = ["nginx"], ChangeOnDashboard = false } });

        Assert.That(_settings.Monitor.Services, Is.EqualTo(new[] { "nginx" }));
        Assert.That(() => Change(new WatchedChange { Services = ["redis"] }), Throws.TypeOf<RejectedException>().With.Message.Contains("changeOnDashboard"));
        Assert.That(() => _keeper.LookAsync(default), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public async Task Nothing_that_was_added_runs_on_its_own_or_can_be_stopped()
    {
        await Change(new WatchedChange { Services = ["redis", "docker:shop"], Websites = [new WatchedSite("shop", "https://shop.example.com/")] });
        var harness = new Harness([new RestartServiceAction(_settings, _services)], _settings.Harness, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock);

        Assert.That(harness.TryTakeAutomaticRun("restart_service", Args.Of(("service", "redis"))), Is.False);
        Assert.That(harness.TryTakeAutomaticRun("restart_service", Args.Of(("service", "nginx"))), Is.True);
        Assert.That(StopServiceAction.Choices(_settings), Is.EqualTo(new[] { "nginx", "docker:db" }));
        Assert.That(TrimContainerLogAction.Choices(_settings), Is.EqualTo(new[] { "docker:db" }));

        var rules = new RuleEngine(_settings.Monitor, 0);
        Snapshot Down() => new(_clock.Now, new MachineMetrics(1, 100, 90, [], 0, 0), [new("redis", ServiceState.Stopped), new("nginx", ServiceState.Stopped)], [new("shop", "https://shop.example.com/", false, 502, 5, null)]);
        rules.Evaluate(Down());
        _clock.Now += TimeSpan.FromMinutes(10);
        var opened = rules.Evaluate(Down()).Opened.ToDictionary(p => p.Key, p => p.MayActAlone);
        Assert.That(opened.GetValueOrDefault("website-down:shop", true), Is.False);
        Assert.That(opened.Where(p => p.Key.EndsWith("redis", StringComparison.Ordinal)).All(p => !p.Value), Is.True);
    }

    [Test]
    public async Task An_action_and_a_check_are_offered_only_while_there_is_something_for_them()
    {
        _keeper.Dispose();
        Start(new Settings { DataPath = "other", Harness = { DryRun = false } });
        var harness = new Harness([new RestartServiceAction(_settings, _services)], _settings.Harness, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock);
        var probes = new ProbeCatalog([new ServiceProbe(_settings, _services, new FakeRunner())]);

        Assert.That(harness.Available, Is.Empty);
        Assert.That(probes.All, Is.Empty);
        await Change(new WatchedChange { Services = ["redis"] });
        Assert.That(harness.Available.Single().Parameters.Single().Choices, Is.EqualTo(new[] { "redis" }));
        Assert.That(probes.All, Has.Count.EqualTo(1));
    }

    private sealed class Watch(string id) : IWatch
    {
        public int Reads { get; private set; }
        public string Id => id;
        public TimeSpan Every => TimeSpan.FromHours(1);

        public Task<WatchReading> ReadAsync(CancellationToken cancellation)
        {
            Reads++;
            return Task.FromResult(new WatchReading([], [id]));
        }
    }

    [Test]
    public async Task The_other_watches_go_on_when_the_list_changes()
    {
        var disk = new Watch("disk");
        var board = new WatchBoard([disk], _clock);
        board.Move([new Watch("certificate:a")]);
        await board.ReadAsync(wait: true, default);
        board.Move([new Watch("certificate:b")]);

        var results = (await board.ReadAsync(wait: true, default)).Results;
        Assert.That(results.Select(r => r.Id), Is.EqualTo(new[] { "disk", "certificate:b" }));
        Assert.That(results.All(r => r.IsKnown), Is.True);
        Assert.That(disk.Reads, Is.EqualTo(1));
    }

    // ---- What the page asks for ----

    private (LocalServer Server, Announcements Announced) Page()
    {
        var audit = new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock);
        var harness = new Harness([], _settings.Harness, audit, _clock);
        var store = new IncidentStore(Path.Combine(_folder.Path, "incidents.json"));
        var probes = new ProbeCatalog([]);
        var announced = new Announcements();
        return (new LocalServer(_settings, new LatestSnapshot(), store, new IncidentDesk(store, probes, new FirstChecks(_settings), harness, new ScriptedModel(), _settings.Llm, [], _clock), probes, harness,
            new BlockList(new FakeFirewall(), Path.Combine(_folder.Path, "blocks.json"), audit, _clock), new AutomationSchedule([], _ => null, _clock), announcers: [announced], watched: _keeper, websites: new WebsiteChecker(new HttpClient(new Web()))), announced);
    }

    private static ServerRequest Request(object change) => new(ServerOperation.ChangeWatched) { Text = JsonSerializer.Serialize(change), By = "ale" };

    [Test]
    public async Task The_page_shows_what_was_found_and_whether_it_works()
    {
        var found = await Page().Server.CallAsync(new ServerRequest(ServerOperation.LookAround), default);

        var sites = JsonDocument.Parse(found.Json).RootElement.GetProperty("websites").EnumerateArray().ToDictionary(w => w.GetProperty("name").GetString()!, w => w.GetProperty("works").GetBoolean());
        // The main one is watched already.
        Assert.That(sites, Is.EqualTo(new Dictionary<string, bool> { ["shop.example.com"] = true, ["old.example.com"] = false }));
    }

    [Test]
    public async Task Everything_is_tried_before_it_is_saved_and_the_change_is_told()
    {
        var (server, announced) = Page();
        object[] both = [new { name = "shop", url = "https://shop.example.com/" }, new { name = "old", url = "https://old.example.com/" }];

        var refused = await server.CallAsync(Request(new { websites = both }), default);
        Assert.That(refused.Status, Is.EqualTo(409));
        Assert.That(refused.Message, Does.Contain("old answers with status 502").And.Not.Contain("shop"));
        Assert.That(_settings.Monitor.Websites, Has.Count.EqualTo(1));
        Assert.That(announced.Texts, Is.Empty);

        var saved = await server.CallAsync(Request(new { websites = both, remove = new[] { "service:nginx" }, anyway = true }), default);
        Assert.That(saved.Json, Does.Contain("shop answers with status 200 in"));
        Assert.That(_settings.Monitor.Websites, Has.Count.EqualTo(3));
        Assert.That(announced.Texts, Has.Count.EqualTo(2));
        Assert.That(announced.Texts[0], Does.Contain("No longer watched, changed by ale: nginx"));

        foreach (var text in new[] { "", "[]", "null", """{"services":null}""", """{"services":[null]}""" })
            Assert.That((await server.CallAsync(new ServerRequest(ServerOperation.ChangeWatched) { Text = text }, default)).Status, Is.EqualTo(400), text);
        var state = JsonDocument.Parse((await server.CallAsync(new ServerRequest(ServerOperation.State), default)).Json).RootElement.GetProperty("watched");
        Assert.That(state.GetProperty("off")[0].GetString(), Is.EqualTo("service:nginx"));
    }

    [Test]
    public async Task A_hub_that_may_only_look_cannot_change_what_is_watched([Values("view", "manage")] string access)
    {
        _settings.Fleet.Access = access;
        using var key = Identity.LoadOrCreate(Path.Combine(_folder.Path, "key.pem"));
        using var link = new FleetLink(_settings.Fleet, key, Page().Server, NullLogger<FleetLink>.Instance);

        var status = (await link.HandleAsync(Request(new { services = new[] { "redis" } }), default)).Status;
        Assert.That(status, Is.EqualTo(access == "manage" ? 200 : 403));
        Assert.That(_settings.Monitor.Services.Contains("redis"), Is.EqualTo(access == "manage"));
    }
}
