using System.Text.Json.Nodes;
using Guardkeep.Metrics;
using Guardkeep.Platform;
using Guardkeep.Rules;
using Guardkeep.Watches;

namespace Guardkeep.Tests;

public class WatchTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => (_folder, _clock.Now) = (new TempFolder(), new FakeClock().Now);

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private string Backup(string name, double hours, int size) => _folder.File(name, new string('x', size), hours / 24);

    private IReadOnlyList<Finding> Look(params string[] files) => new BackupWatch(new BackupSettings { Name = "shop", Path = _folder.Path, Files = [.. files] }, _clock).Read().Findings;

    [Test]
    public void Every_kind_of_backup_file_needs_a_fresh_one()
    {
        Backup("db-1.dump", 30, 1000);
        Backup("db-2.dump", 6, 990);
        Backup("users-1.dump", 30, 1000);

        Assert.That(Look("db-*.dump"), Is.Empty);
        Assert.That(Look(), Is.Empty);
        Assert.That(Look("db-*.dump", "users-*.dump").Single().Details, Does.Contain("users-1.dump").And.Not.Contain("db-2"));
        Assert.That(Look("other-*").Single().Details, Does.Contain("no such file"));
    }

    [Test]
    public void A_backup_that_shrank_or_is_empty_is_a_problem_but_not_while_it_is_written()
    {
        Backup("db-1.dump", 6, 1000);
        Backup("db-2.dump", 0.01, 10);
        Assert.That(Look("db-*"), Is.Empty);

        _clock.Now = _clock.Now.AddHours(1);
        Assert.That(Look("db-*").Single().Details, Does.Contain("the one before it"));
        File.WriteAllText(Path.Combine(_folder.Path, "db-2.dump"), "");
        File.SetLastWriteTimeUtc(Path.Combine(_folder.Path, "db-2.dump"), _clock.Now.UtcDateTime.AddMinutes(-30));
        Assert.That(Look("db-*").Single().Details, Does.Contain("has only 0"));
    }

    [Test]
    public void A_missing_backup_folder_is_a_problem() =>
        Assert.That(new BackupWatch(new BackupSettings { Name = "x", Path = Path.Combine(_folder.Path, "gone") }, _clock).Read().Findings, Has.Count.EqualTo(1));

    [Test]
    public void Certificates_with_a_short_life_are_not_reported_too_early()
    {
        var now = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        int Findings(int lived, int left) => CertificateWatch.Judge("shop", (now.AddDays(-lived), now.AddDays(left)), 14, now).Findings.Count;

        Assert.That((Findings(70, 20), Findings(80, 10), Findings(1, 5), Findings(5, 1), Findings(90, -1)), Is.EqualTo((0, 1, 0, 1, 1)));
    }

    [Test]
    public void Security_updates_are_told_from_others()
    {
        const string Simulation = """
            Inst libssl3t64 [3.0.13-0ubuntu3.4] (3.0.13-0ubuntu3.5 Ubuntu:24.04/noble-updates, Ubuntu:24.04/noble-security [amd64])
            Inst vim [2:9.1.0016-1ubuntu7.8] (2:9.1.0016-1ubuntu7.9 Ubuntu:24.04/noble-updates [amd64])
            Inst openssl [3.0.15-1~deb12u1] (3.0.16-1~deb12u1 Debian-Security:12/stable-security [amd64]) []
            Inst linux-image-6.8.0-60-generic (6.8.0-60.63 Ubuntu:24.04/noble-security [amd64])
            Conf libssl3t64 (3.0.13-0ubuntu3.5 Ubuntu:24.04/noble-updates, Ubuntu:24.04/noble-security [amd64])
            """;
        Assert.That(AptPackages.Security(Simulation), Is.EqualTo(new[] { new PackageUpdate("libssl3t64", "3.0.13-0ubuntu3.4", "3.0.13-0ubuntu3.5"), new PackageUpdate("openssl", "3.0.15-1~deb12u1", "3.0.16-1~deb12u1") }));
    }

    [Test]
    public async Task An_update_counts_from_when_it_was_first_seen_also_after_a_restart()
    {
        var runner = new FakeRunner((_, _) => new ProcessResult(0, "Inst a [1] (2 Ubuntu:24.04/noble-security [amd64])", ""));
        UpdatesWatch New() => new(new SystemSettings(), new AptPackages(runner), Path.Combine(_folder.Path, "updates.json"), _clock);

        Assert.That((await New().ReadAsync(default)).Findings, Is.Empty);
        _clock.Now = _clock.Now.AddDays(3.1);
        Assert.That((await New().ReadAsync(default)).Findings.Single().Details, Does.Contain("a 1 → 2"));
    }

    [Test]
    public void Inodes_and_swap_are_read()
    {
        Assert.That(ResourcesWatch.ParseInodes("Mounted on IUse%\n/ 12%\n/mnt/my disk 95%\n/boot/efi -"), Is.EqualTo(new[] { ("/", 12), ("/mnt/my disk", 95) }));
        Assert.That(ResourcesWatch.SwapUsed(["MemTotal: 100 kB", "SwapTotal:  1000 kB", "SwapFree: 250 kB"]), Is.EqualTo(75));
        Assert.That(ResourcesWatch.SwapUsed(["SwapTotal: 0 kB", "SwapFree: 0 kB"]), Is.Null);
    }

    [Test]
    public void A_disk_warns_before_it_fails()
    {
        Assert.That(DiskHealthWatch.Warnings(JsonNode.Parse("""{"smart_status":{"passed":true},"ata_smart_attributes":{"table":[{"id":197,"raw":{"value":8}},{"id":9,"raw":{"value":40000}}]}}""")!), Is.EqualTo(new[] { "8 sectors that cannot be read" }));
        Assert.That(DiskHealthWatch.Warnings(JsonNode.Parse("""{"smart_status":{"passed":true},"nvme_smart_health_information_log":{"critical_warning":0,"percentage_used":3,"media_errors":0}}""")!), Is.Empty);
        Assert.That(DiskHealthWatch.Warnings(JsonNode.Parse("""{"smart_status":{"passed":false}}""")!), Has.Count.EqualTo(1));
    }

    [Test]
    public void The_usage_of_a_container_leaves_out_what_the_kernel_can_drop()
    {
        var container = JsonNode.Parse("""{"RestartCount":2,"HostConfig":{"Memory":1000},"State":{"OOMKilled":false}}""")!;
        var stats = JsonNode.Parse("""{"memory_stats":{"usage":900,"stats":{"inactive_file":400}},"cpu_stats":{"cpu_usage":{"total_usage":300},"system_cpu_usage":2000,"online_cpus":2},"precpu_stats":{"cpu_usage":{"total_usage":100},"system_cpu_usage":1000}}""");
        var usage = ContainerWatch.Read("shop", container, stats, null);

        Assert.That((usage.Memory, usage.MemoryLimit, usage.RestartCount), Is.EqualTo((500L, (long?)1000L, 2L)));
        Assert.That(usage.CpuPercent, Is.EqualTo(40).Within(0.01));
    }

    private Snapshot At(double minutes, params WatchResult[]? watches) => new(_clock.Now.AddMinutes(minutes), new MachineMetrics(0, 100, 0, [], 0, 0), [], []) { Watches = watches };

    [Test]
    public void What_a_watch_finds_opens_a_problem_and_what_it_cannot_read_closes_none()
    {
        var rules = new RuleEngine(new MonitorSettings(), 4);
        var bad = new WatchResult("backup:shop", [new Finding("", "Too old", "x")], []);

        Assert.That(rules.Evaluate(At(0, bad)).Opened.Single().Key, Is.EqualTo("watch:backup:shop"));
        Assert.That(rules.Evaluate(At(1, bad with { Findings = [], IsKnown = false })).ClosedKeys, Is.Empty);
        Assert.That(rules.Evaluate(At(2, null)).ClosedKeys, Is.Empty);
        Assert.That(rules.Evaluate(At(3, bad with { Findings = [] })).ClosedKeys, Is.EqualTo(new[] { "watch:backup:shop" }));
    }

    private sealed class Counting(Func<int, WatchReading> read) : IWatch
    {
        public int Reads { get; private set; }
        public string Id => "x";
        public TimeSpan Every => TimeSpan.FromHours(1);
        public Task<WatchReading> ReadAsync(CancellationToken cancellation) => Task.FromResult(read(++Reads));
    }

    [Test]
    public async Task A_watch_runs_when_it_is_due_and_after_an_action()
    {
        var watch = new Counting(n => n == 3 ? throw new InvalidOperationException("broken") : new WatchReading([], [$"{n}"]));
        var board = new WatchBoard([watch], _clock);
        async Task<WatchResult> Read() => (await board.ReadAsync(wait: true, default)).Results.Single();

        await Read();
        Assert.That((await Read()).Lines, Is.EqualTo(new[] { "1" }));
        board.Refresh();
        Assert.That((await Read()).Lines, Is.EqualTo(new[] { "2" }));
        _clock.Now = _clock.Now.AddHours(1);
        Assert.That(await Read(), Has.Property("IsKnown").False.And.Property("Problem").EqualTo("broken"));
        _clock.Now = _clock.Now.AddMinutes(6);
        Assert.That((await Read()).Lines, Is.EqualTo(new[] { "4" }), "What failed is tried again sooner");
    }
}
