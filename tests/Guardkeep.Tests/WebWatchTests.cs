using System.Globalization;
using System.Text.Json.Nodes;
using Guardkeep.Actions;
using Guardkeep.Kits;
using Guardkeep.Platform;
using Guardkeep.Probes;
using Guardkeep.Setup;
using Guardkeep.Watches;

namespace Guardkeep.Tests;

public class WebWatchTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private string Lines(int count, int status, string path, double minutesAgo = 1) => string.Concat(Enumerable.Repeat(
        $"203.0.113.9 - - [{_clock.Now.AddMinutes(-minutesAgo).ToString("dd/MMM/yyyy:HH:mm:ss", CultureInfo.InvariantCulture)} +0000] \"GET {path} HTTP/1.1\" {status} 10 \"-\" \"x\"\n", count));

    private Task<WatchReading> ReadAsync(string content) =>
        new WebErrorsWatch(new NamedPath { Name = "web", Path = _folder.File("web.log", content) }, new WebErrorSettings(), new LogReader(new DockerClient(new HttpClient())), _clock).ReadAsync(default);

    [Test]
    public async Task Many_failed_requests_are_a_problem_and_name_the_pages()
    {
        var finding = (await ReadAsync(Lines(80, 200, "/") + Lines(12, 502, "/pay?card=1") + Lines(8, 500, "/cart"))).Findings.Single();
        Assert.That(finding.Details, Does.Contain("20 of 100").And.Contain("12 times 502 for /pay\n").And.Contain("8 times 500 for /cart").And.Not.Contain("card"));
    }

    [Test]
    public async Task Few_or_old_failures_and_missing_pages_are_none()
    {
        Assert.That((await ReadAsync(Lines(9, 500, "/"))).Findings, Is.Empty);
        Assert.That((await ReadAsync(Lines(300, 200, "/") + Lines(20, 500, "/"))).Findings, Is.Empty);
        Assert.That((await ReadAsync(Lines(50, 500, "/", minutesAgo: 6) + Lines(50, 404, "/x"))).Lines.Single(), Does.Contain("0 of 50"));
    }

    [Test]
    public async Task Another_log_says_nothing() => Assert.That((await ReadAsync("2026-12-25 error 500\n")).Lines, Is.Empty);

    [TestCase(0, 0)]
    [TestCase(1, 1)]
    [TestCase(127, 0)]
    public async Task Only_a_web_server_that_finds_mistakes_has_a_problem(int exitCode, int findings)
    {
        var runner = new FakeRunner((_, _) => new ProcessResult(exitCode, "", "unknown directive \"nonsense\""));
        var reading = await new WebConfigurationWatch("nginx", new ServiceReloader(runner, new DockerClient(new HttpClient()))).ReadAsync(default);
        Assert.That(reading.Findings, Has.Count.EqualTo(findings));
        if (findings > 0) Assert.That(reading.Findings[0].Details, Does.Contain("nonsense"));
    }

    private static string Value(string page, string find, string of = "", double above = 1e9) =>
        new ValueWatch(new ValueSettings { Name = "x", Find = find, Of = of, Above = above }, new HttpClient()).Judge(page) is var r ? r.Lines[0] + (r.Findings.Count > 0 ? "!" : "") : "";

    [Test]
    public void Numbers_are_found_on_the_usual_status_pages()
    {
        Assert.That(Value("Active connections: 12 \nserver accepts handled requests\n 5 5 9\n", "Active connections:", above: 10), Is.EqualTo("x: 12!"));
        Assert.That(Value("Total Accesses: 9\nBusyWorkers: 3\nIdleWorkers: 47\n", "IdleWorkers:"), Is.EqualTo("x: 47"));
        Assert.That(Value("idle processes:       1\nactive processes:     4\ntotal processes:      5\n", "active processes:", "total processes:", 75), Is.EqualTo("x: 80%!"));

        const string Prometheus = "# HELP jvm_used x\njvm_used_max 7\njvm_used{area=\"heap\",id=\"a } b\"} 1.5E3\njvm_used{area=\"heap\",id=\"c\"} 500 1766600000000\njvm_used{area=\"nonheap\"} 9\njvm_max{area=\"heap\"} 8000\n";
        Assert.That(Value(Prometheus, "jvm_used{area=\"heap\"", "jvm_max{area=\"heap\"}"), Is.EqualTo("x: 25%"));
        Assert.That(Value(Prometheus, "jvm_used"), Is.EqualTo("x: 2009"));
        Assert.That(() => Value(Prometheus, "jvm"), Throws.TypeOf<ProcessFailedException>());
        Assert.That(() => Value("<html>", "BusyWorkers:"), Throws.TypeOf<ProcessFailedException>());
    }

    [Test]
    public async Task A_reboot_counts_from_the_first_update_that_needed_it()
    {
        var flag = _folder.File("reboot-required");
        File.SetLastWriteTimeUtc(flag, _clock.Now.UtcDateTime);
        File.WriteAllText(flag + ".pkgs", "libc6\na\nb\nc\nd\na\n");
        var made = _clock.Now.AddDays(-40).ToUnixTimeSeconds();
        async Task<WatchReading> Read(string stat) => await new RebootWatch(new SystemSettings(), new FakeRunner((_, _) => new ProcessResult(0, stat, "")), _clock, flag).ReadAsync(default);
        Assert.That((await Read($"{made}\n")).Findings.Single().Details, Does.Contain("40 days, because of libc6, a, 2 more, d."));
        Assert.That((await Read("0\n")).Lines.Single(), Does.Contain("since 0 days"));
        if (!OperatingSystem.IsLinux()) return;
        // The file is made now, and written again in 40 days.
        _clock.Now = DateTimeOffset.UtcNow.AddDays(40);
        File.SetLastWriteTimeUtc(flag, _clock.Now.UtcDateTime);
        Assert.That((await new RebootWatch(new SystemSettings(), new ProcessRunner(), _clock, flag).ReadAsync(default)).Lines.Single(), Does.Contain("since 40 days"));
    }

    [Test]
    public void The_container_says_who_the_user_of_the_database_is()
    {
        var kit = KitFiles.BuiltIn.First(k => k.Name == "postgres");
        var found = KitRunner.OptionsOf(kit, new JsonObject { ["Config"] = new JsonObject { ["Env"] = new JsonArray("POSTGRES_USER=shop", "POSTGRES_DB=other") } });
        var use = new KitUse { Kit = "postgres", Name = "db", In = "docker:db" };
        string User() => string.Join(' ', (new KitPlace(use, kit) { Found = found }).Fill(["-U", "{user}", "-d", "{database}"]));
        Assert.That(User(), Is.EqualTo("-U shop -d postgres"));
        use.Options["user"] = "monitor";
        Assert.That(User(), Is.EqualTo("-U monitor -d postgres"));
    }

    [Test]
    public async Task A_password_goes_into_the_environment_and_never_into_the_arguments()
    {
        var kit = KitFiles.BuiltIn.First(k => k.Name == "mysql");
        var container = new JsonObject { ["Config"] = new JsonObject { ["Env"] = new JsonArray("PATH=/bin", "MYSQL_ROOT_PASSWORD=a=b") } };
        var use = new KitUse { Kit = "mysql", Name = "db", In = "docker:db" };
        Assert.That(KitRunner.EnvironmentOf(new KitPlace(use, kit), container), Is.EqualTo(new Dictionary<string, string> { ["MYSQL_PWD"] = "a=b" }));
        use.Environment["MYSQL_PWD"] = "own";
        Assert.That(KitRunner.EnvironmentOf(new KitPlace(use, kit), container)["MYSQL_PWD"], Is.EqualTo("own"));

        var runner = new FakeRunner((_, _) => new ProcessResult(0, "1", ""));
        use.In = "";
        await new KitRunner(runner, new DockerClient(new HttpClient())).ChangeAsync(new KitPlace(use, kit), kit.Actions[0].Run, 10, default);
        Assert.That(string.Join(' ', runner.Calls.Single().Arguments), Does.Not.Contain("own"));
        Assert.That(runner.Environments.Single()!["MYSQL_PWD"], Is.EqualTo("own"));
    }

    [Test]
    public void The_kits_of_the_settings_are_not_proposed_again() =>
        Assert.That(KitCommand.Used("{ // comment\n \"Kits\": [{ \"kit\": \"redis\", \"in\": \"docker:a\", }, { \"kit\": \"mysql\" }] }"), Is.EquivalentTo(new[] { ("redis", "docker:a", ""), ("mysql", "", "") }));

    [Test]
    public void Failed_requests_are_explained_by_the_error_log()
    {
        var settings = new Settings();
        settings.Diagnostics.Logs = [new NamedPath { Name = "nginx-access", Path = "/a" }, new NamedPath { Name = "nginx-error", Path = "/b" }, new NamedPath { Name = "app", Path = "/c" }];
        string Log(string of) => new FirstChecks(settings).For($"watch:web-errors:{of}").Single().Arguments["log"];
        Assert.That((Log("nginx-access"), Log("app")), Is.EqualTo(("nginx-error", "app")));
    }

    [Test]
    public void Mistakes_in_values_are_found()
    {
        var settings = new Settings();
        settings.Monitor.Values = [new ValueSettings { Name = "a", Url = "ftp://x" }, new ValueSettings { Name = "a", Url = "http://x", Find = "y", Above = 1, Minutes = -1 }];
        var problems = string.Join('\n', SettingsCheck.Problems(settings));
        foreach (var part in new[] { "every value needs its own name", "not an http", "find must", "set above or below", "cannot be negative" }) Assert.That(problems, Does.Contain(part));
    }
}
