using System.Net;
using System.Text.Json;
using Guardkeep.Actions;
using Guardkeep.Attacks;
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
        _keeper = new WatchedKeeper(settings, _list, _services, _ => Task.FromResult(new FoundHere(["nginx", "redis"], ["main.example.com", "shop.example.com", "old.example.com"], "nginx", []) { WebLogs = [new FoundWebLog("docker:proxy", 40)], Kits = [Shop, new KitUse { Kit = "redis", Name = "broken", In = "docker:broken" }] }), (_, _) => { },
            (use, _) => Task.FromResult(use.Name == "broken" ? "no answer" : null));
    }

    private static readonly KitUse Shop = new() { Kit = "postgres", Name = "shop-db", In = "docker:shop-db", Environment = { ["PGPASSWORD"] = "secret" } };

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

    private WatchedBackup Backup(string name = "shop") => new(name, _folder.Path) { Files = ["*.dump"] };

    [Test]
    public async Task A_backup_is_tested_with_a_watched_database_and_nothing_else()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder.Path, "shop.dump"), "x");
        // It is not watched yet, so nobody checked what it is.
        Assert.ThrowsAsync<RejectedException>(() => Change(new WatchedChange { Backups = [Backup() with { TestWith = "shop-db" }], Anyway = true }));
        await Change(new WatchedChange { Kits = ["shop-db"], Backups = [Backup() with { TestWith = "shop-db" }], Anyway = true });
        Assert.That(_settings.Monitor.Backups.Single().Test, Is.EqualTo(new RestoreTestSettings { Database = "shop-db" }));
        Assert.That(_settings.Monitor.IsAddedWatch($"restore:{Backup().Name}"), Is.True);
        // This keeper was made without tests.
        Assert.ThrowsAsync<RejectedException>(() => _keeper.TestBackupAsync(Backup().Name, "ale", CancellationToken.None));
    }

    [Test]
    public async Task Disks_backups_applications_and_certificates_count_at_once_and_after_a_restart()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder.Path, "a.dump"), "x");
        var disk = OperatingSystem.IsWindows() ? @"C:\" : "/";
        var answer = await Change(new WatchedChange { Disks = [new WatchedDisk(disk) { FreeGb = 5 }], Backups = [Backup()], Kits = ["shop-db"], Certificates = ["Mail.example.com:993"] });
        Assert.That(answer.Doubts, Is.Empty);
        Check();

        _keeper.Dispose();
        Start(new Settings());
        Check();

        await Change(new WatchedChange { Remove = [$"disk:{disk}", "backup:shop", "kit:shop-db", "certificate:mail.example.com:993"] });
        Assert.That(_settings.Monitor.Disks, Is.Empty);
        Assert.That(_settings.Monitor.Backups, Is.Empty);
        Assert.That(_settings.AllKitPlaces(), Is.Empty);
        Assert.That(_settings.Monitor.CertificateSites().Select(c => c.Name), Does.Not.Contain("mail.example.com:993"));

        void Check()
        {
            Assert.That(_settings.Monitor.Disks.Single(), Has.Property("FreeGb").EqualTo(5));
            Assert.That(_settings.Monitor.IsChosenDisk(disk), Is.True);
            Assert.That(_settings.Monitor.Backups.Single(), Has.Property("Path").EqualTo(_folder.Path).And.Property("Run").Empty);
            Assert.That(_settings.AddedKitPlaces().Single().Use.Environment["PGPASSWORD"], Is.EqualTo("secret"));
            Assert.That(_settings.KitPlaces, Is.Empty, "only those have actions");
            Assert.That(_settings.Monitor.CertificateSites().Select(c => c.Url), Does.Contain("https://mail.example.com:993/"));
            foreach (var id in new[] { "backup:shop", "kit:shop-db:connections", "certificate:mail.example.com:993" }) Assert.That(_settings.Monitor.IsAddedWatch(id), Is.True, id);
            Assert.That(_settings.Monitor.IsAddedWatch("backup:shop2"), Is.False);
        }
    }

    [Test]
    public void The_keeper_refuses_backups_disks_applications_and_certificates_that_are_not_allowed()
    {
        var rooted = OperatingSystem.IsWindows() ? @"C:\" : "/";
        WatchedChange[] wrong =
        [
            new() { Backups = [Backup() with { Path = "backups" }] }, new() { Backups = [Backup() with { Path = rooted }] }, new() { Backups = [Backup() with { Path = OperatingSystem.IsWindows() ? @"\\pc\share" : "/etc/ssl" }] },
            new() { Backups = [Backup() with { Path = OperatingSystem.IsWindows() ? @"C:\Windows\Temp" : "/home/../proc/1" }] }, new() { Backups = [Backup() with { Files = ["../x"] }] }, new() { Backups = [Backup("a:b")] },
            new() { Backups = [Backup(), Backup()] }, new() { Backups = [Backup() with { MaxAgeHours = double.NaN }] }, new() { Backups = [Backup() with { Files = null! }] },
            new() { Disks = [new WatchedDisk("data")] }, new() { Disks = [new WatchedDisk(rooted) { Percent = 101 }] }, new() { Disks = [new WatchedDisk(rooted) { FreeGb = -1 }] },
            new() { Kits = ["postgresql"] }, new() { Kits = ["shop-db", "shop-db"] }, new() { Certificates = ["https://example.com"] }, new() { Certificates = ["-x"] }, new() { Certificates = ["a b"] }, new() { Certificates = ["main"] },
            new() { Certificates = ["example.com:99999"] }, new() { Remove = ["backup:none"] }, new() { Remove = ["disk:/none"] }, new() { Remove = ["kit:none"] }, new() { Remove = ["certificate:none"] }, new() { Kits = null! },
        ];
        foreach (var change in wrong) Assert.That(() => Change(change with { Anyway = true }), Throws.TypeOf<RejectedException>(), JsonSerializer.Serialize(change with { Backups = change.Backups.Select(b => b with { MaxAgeHours = 1 }).ToList() }));
        Assert.That(File.Exists(Path.Combine(_folder.Path, "watched.json")), Is.False);
    }

    [Test]
    public async Task What_cannot_be_read_is_doubted()
    {
        Assert.That((await Change(new WatchedChange { Kits = ["broken"] })).Doubts.Single(), Does.Contain("no answer"));
        Assert.That((await Change(new WatchedChange { Backups = [Backup()] })).Doubts.Single(), Does.Contain("no such file"));
        Assert.That(_settings.Monitor.Backups, Is.Empty);
    }

    [Test]
    public async Task A_backup_and_a_certificate_of_the_settings_file_can_be_left_out()
    {
        _keeper.Dispose();
        Start(new Settings { Monitor = { Websites = [new WebsiteSettings { Name = "main", Url = "https://main.example.com/" }], Backups = [new BackupSettings { Name = "db", Path = _folder.Path, Run = ["dump"] }] } });
        var before = Guardkeep.Helper.HelperProtocol.Fingerprint(_settings);
        await Change(new WatchedChange { Remove = ["certificate:main", "backup:db"] });
        Assert.That(_settings.Monitor.CertificateSites(), Is.Empty);
        Assert.That(_settings.Monitor.CertificatesNotWatched().Single().Name, Is.EqualTo("main"));
        Assert.That(_settings.Monitor.Backups, Is.Empty);
        Assert.That(Guardkeep.Helper.HelperProtocol.Fingerprint(_settings), Is.EqualTo(before), "or service and helper would think that their settings differ");
        await Change(new WatchedChange { Restore = ["certificate:main", "backup:db"] });
        Assert.That(_settings.Monitor.CertificateSites().Single().Name, Is.EqualTo("main"));
        Assert.That(_settings.Monitor.Backups.Single().Run, Is.Not.Empty);
    }

    [Test]
    public async Task A_disk_with_a_limit_from_the_dashboard_is_never_cleaned_without_asking()
    {
        var disk = OperatingSystem.IsWindows() ? @"C:\" : "/";
        Snapshot Full() => new(_clock.Now, new MachineMetrics(1, 100, 90, [new DiskUsage(disk, 100L << 30, 30L << 30)], 0, 0), [], []);
        var rules = new RuleEngine(_settings.Monitor, 0);
        Assert.That(rules.Evaluate(Full()).Opened, Is.Empty);
        await Change(new WatchedChange { Disks = [new WatchedDisk(disk) { FreeGb = 40 }] });
        var opened = rules.Evaluate(Full()).Opened.ToList();
        _clock.Now += TimeSpan.FromHours(1);
        Assert.That(opened.Concat(rules.Evaluate(Full()).Opened).Single(), Has.Property("MayActAlone").False);
    }

    [Test]
    public void What_is_new_is_told_once_and_only_when_it_stays()
    {
        var path = Path.Combine(_folder.Path, "new.json");
        var news = new NewHere(path, _clock);
        FoundHere Here(params string[] services) => new(services, [], null, []);
        Assert.That(news.Take(Here("nginx") with { Notes = ["The containers could not be read."] }), Is.Empty);
        Assert.That(news.Take(Here("nginx", "docker:db")), Is.Empty, "the first look only remembers");
        Assert.That(news.Take(Here("nginx", "docker:shop")), Is.Empty);
        Assert.That(news.Take(Here("nginx")), Is.Empty);
        Assert.That(news.Take(Here("nginx", "docker:shop")), Is.Empty, "it was away in between");
        Assert.That(news.Take(Here("nginx", "docker:shop")).Single().Title, Is.EqualTo("A new container is running: shop"));
        Assert.That(news.Take(Here("nginx", "docker:shop")), Is.Empty);

        news = new NewHere(path, _clock);
        Assert.That(news.Open.Single().Key, Is.EqualTo("service:docker:shop"));
        Assert.That(news.Close("service:docker:shop"), Is.True);
        Assert.That(news.Close("service:docker:shop"), Is.False);
        news.Take(Here("nginx", "docker:shop"));
        Assert.That(news.Take(Here("nginx", "docker:shop")), Is.Empty);
        Assert.That(news.Open, Is.Empty);
    }

    [Test]
    public void What_is_known_is_not_found_again()
    {
        _settings.Monitor.Backups = [new BackupSettings { Name = "all", Path = _folder.Path, Recursive = true }];
        var found = new FoundHere(["nginx", "redis"], ["main.example.com", "shop.example.com"], null, [])
        {
            Kits = [Shop], Backups = [new FoundBackup(new WatchedBackup("one", Path.Combine(_folder.Path, "one")), ""), new FoundBackup(new WatchedBackup("two", _folder.Path + "2"), "")],
        }.WithoutKnown(_settings);
        Assert.That(found.Services, Is.EqualTo(new[] { "redis" }));
        Assert.That(found.Hosts, Is.EqualTo(new[] { "shop.example.com" }));
        Assert.That(found.Backups.Single().Backup.Name, Is.EqualTo("two"));
        Assert.That(found.Kits, Has.Count.EqualTo(1));
    }

    [Test]
    public void Folders_with_backups_are_found()
    {
        foreach (var (folder, file, hours) in new[] { ("backups/shop", "shop-1.dump", 3), ("backups/old", "x.tar.gz", 400), ("backups/notes", "readme.md", 1) })
        {
            var full = Path.Combine(_folder.Path, folder);
            Directory.CreateDirectory(full);
            File.WriteAllText(Path.Combine(full, file), "x");
            File.SetLastWriteTimeUtc(Path.Combine(full, file), DateTime.UtcNow.AddHours(-hours));
        }

        var found = Guardkeep.Setup.FoundBackups.Look([Path.Combine(_folder.Path, "backups"), Path.Combine(_folder.Path, "none")], DateTime.UtcNow);
        Assert.That(found.Select(f => (f.Backup.Name, f.IsRecent)), Is.EqualTo(new[] { ("old", false), ("shop", true) }));
    }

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
    public async Task What_is_not_watched_can_leave_the_list_and_come_back()
    {
        Assert.ThrowsAsync<RejectedException>(() => Change(new WatchedChange { Hide = ["service:nginx"] }), "It is still watched.");
        await Change(new WatchedChange { Remove = ["service:nginx", "service:docker:db"] });
        await Change(new WatchedChange { Hide = ["service:nginx", "service:docker:db"] });
        Assert.That((_list.Choices.Off.Count, _list.Choices.Hidden), Is.EqualTo((2, new[] { "service:nginx", "service:docker:db" })).Using<(int, IReadOnlyList<string>)>((a, b) => a.Item1 == b.Item1 && a.Item2.SequenceEqual(b.Item2)));

        // The settings file no longer names one of them, and after a restart neither is watched.
        Start(new Settings { Monitor = { Services = ["nginx"] } });
        Assert.That(_settings.Monitor.Services, Is.Empty);
        await Change(new WatchedChange { Hide = ["service:docker:db"] });
        Assert.That(_list.Choices.Off, Is.EqualTo(new[] { "service:nginx" }), "Nothing is left of the other.");

        await Change(new WatchedChange { Services = ["nginx"] });
        Assert.That(_settings.Monitor.Services, Is.EqualTo(new[] { "nginx" }));
        Assert.That(_list.Choices.Hidden, Is.Empty);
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

    [Test]
    public async Task Attacks_are_watched_at_once_and_only_in_logs_that_were_found()
    {
        Start(new Settings { Diagnostics = { Logs = [new NamedPath { Name = "nginx-access", Path = "/var/log/nginx/access.log" }] } });
        await _keeper.ChangeAsync(new WatchedChange { Attacks = new WatchedAttacks(true, ["docker:proxy"]) }, "ale", default);
        Assert.That((_settings.Attacks.Enabled, _settings.Attacks.Logs.Single()), Is.EqualTo((true, "docker:proxy")));
        Assert.That(_settings.Diagnostics.Logs.Select(l => l.Path), Is.EqualTo(new[] { "/var/log/nginx/access.log", "docker:proxy" }), "The AI can read it.");

        Assert.ThrowsAsync<RejectedException>(() => _keeper.ChangeAsync(new WatchedChange { Attacks = new WatchedAttacks(true, ["/etc/shadow"]) }, "ale", default));
        Assert.ThrowsAsync<RejectedException>(() => _keeper.ChangeAsync(new WatchedChange { Attacks = new WatchedAttacks(true, ["docker:db"]) }, "ale", default));
        Assert.That((await _keeper.ChangeAsync(new WatchedChange { Attacks = new WatchedAttacks(true, ["nginx-access"]) }, "ale", default)).Doubts, Has.Count.EqualTo(1));

        // Another change keeps it, and so does a restart.
        await _keeper.ChangeAsync(new WatchedChange { Services = ["redis"] }, "ale", default);
        Start(new Settings());
        Assert.That((_settings.Attacks.Enabled, _settings.Attacks.Logs.Single()), Is.EqualTo((true, "docker:proxy")));

        var (server, announced) = Page();
        var off = await server.CallAsync(Request(new { attacks = new { on = false, logs = Array.Empty<string>() } }), default);
        Assert.That((off.Status, _settings.Attacks.Enabled, _settings.Diagnostics.Logs.Count), Is.EqualTo((200, false, 0)));
        Assert.That(announced.Texts.Single(), Does.Contain("No longer watched, changed by ale: attacks"));
        Assert.That((await server.CallAsync(Request(new { attacks = new { on = true } }), default)).Status, Is.EqualTo(400));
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
