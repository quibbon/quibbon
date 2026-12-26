using Guardkeep.Actions;
using Guardkeep.Incidents;
using Guardkeep.Kits;
using Guardkeep.Platform;

namespace Guardkeep.Tests;

public class KitTests
{
    private const string Shop = """
        {
          "name": "shop", "title": "Shop", // a comment
          "options": [{ "name": "tenant", "default": "main", "allowed": "[a-z]+" }],
          "monitors": [{ "name": "queue", "title": "Waiting jobs", "above": 100, "minutes": 2, "run": ["shopctl", "queue", "{tenant}"] }],
          "checks": [{ "name": "jobs", "description": "the waiting jobs", "run": ["shopctl", "jobs"] }],
          "actions": [
            { "name": "drop_job", "description": "Deletes one job", "risk": "low", "run": ["shopctl", "drop", "--id={id}"], "verify": "queue",
              "parameters": [{ "name": "id", "description": "The job", "allowed": "[0-9]+", "seenIn": "jobs" }] }
          ]
        }
        """;

    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private Settings Load(string kit, KitUse? use = null, params string[] expected)
    {
        _folder.File("kits/shop.json", kit);
        var settings = new Settings { Kits = [use ?? new KitUse { Kit = "shop", Name = "web" }] };
        var problems = KitFiles.Load(settings, Path.Combine(_folder.Path, "kits"));
        if (expected.Length == 0) Assert.That(problems, Is.Empty);
        foreach (var part in expected) Assert.That(problems, Has.Some.Contains(part));
        return settings;
    }

    private static KitRunner Runner(FakeRunner runner) => new(runner, new DockerClient(new HttpClient()));

    private static string DocumentPath([System.Runtime.CompilerServices.CallerFilePath] string file = "") =>
        Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "docs", "kits.md");

    [Test]
    public void The_kit_in_the_documentation_is_valid()
    {
        var text = File.ReadAllText(DocumentPath());
        Assert.That(KitFiles.Problems(KitFiles.Parse(text.Split("```json").Single(t => t.Contains("\"monitors\"", StringComparison.Ordinal)).Split("```")[0])), Is.Empty);
    }

    [Test]
    public void An_application_with_a_service_for_each_account_is_set_up_with_what_the_service_knows()
    {
        var use = Setup.ServerScan.ForAccount(KitFiles.BuiltIn.First(k => k.Name == "pm2"), "Web_1", "PATH=/home/web/node/bin:/usr/bin PM2_HOME=/home/web/.pm2 OTHER=x EMPTY=");

        Assert.That((use.Name, use.RunAs), Is.EqualTo(("pm2-web-1", "Web_1")));
        Assert.That(use.Environment, Is.EquivalentTo(new Dictionary<string, string> { ["PATH"] = "/home/web/node/bin:/usr/bin", ["PM2_HOME"] = "/home/web/.pm2" }));
    }

    [TestCase("shop", true)]
    [TestCase("shop.api-2", true)]
    [TestCase("all", false)]
    [TestCase("allies", true)]
    [TestCase("0", false)]
    [TestCase("other.config.js", false)]
    [TestCase("/x/", false)]
    public void Pm2_gets_only_names_of_apps(string name, bool allowed)
    {
        foreach (var action in KitFiles.BuiltIn.First(k => k.Name == "pm2").Actions) Assert.That(KitFiles.IsAllowed(name, action.Parameters[0].Allowed), Is.EqualTo(allowed), action.Name);
    }

    [Test]
    public void The_kits_that_come_with_guardkeep_are_valid()
    {
        Assert.That(KitFiles.BuiltIn.Select(k => k.Name), Does.Contain("postgres"));
        foreach (var kit in KitFiles.BuiltIn) Assert.That(KitFiles.Problems(kit), Is.Empty, kit.Name);
    }

    [TestCase("\"[0-9]+\"", "\"\"", "needs an allowed regular expression")]
    [TestCase("{tenant}", "{nobody}", "{nobody} is neither")]
    [TestCase("\"shopctl\", \"drop\"", "\"{id}\", \"drop\"", "fixed program")]
    [TestCase("\"shopctl\", \"drop\"", "\"drop.cmd\", \"drop\"", ".cmd")]
    [TestCase("\"seenIn\": \"jobs\"", "\"seenIn\": \"queue\"", "seenIn")]
    [TestCase("\"risk\": \"low\"", "\"risk\": \"none\"", "risk")]
    [TestCase("\"name\": \"shop\"", "\"name\": \"postgres\"", "already is a kit")]
    [TestCase("\"above\"", "\"abve\"", "cannot be read")]
    public void Mistakes_in_a_kit_are_found(string old, string text, string problem)
    {
        Assert.That(Shop, Does.Contain(old));
        Load(Shop.Replace(old, text, StringComparison.Ordinal), null, problem);
    }

    [Test]
    public void Mistakes_in_the_use_of_a_kit_are_found() => Load(Shop, new KitUse { Kit = "shop", Name = "Web 1", In = "web", RunAs = "a b", Options = { ["tenant"] = "x; y", ["other"] = "1" }, Limits = { ["jobs"] = 1 }, Off = ["nothing"] },
        "small letters", "docker:", "not the name of an account", "tenant must match", "no option 'other'", "no monitor 'jobs'", "nothing named");

    [TestCase(101, 1, null)]
    [TestCase(100, 0, null)]
    [TestCase(60, 1, 50.0)]
    public async Task A_monitor_compares_the_first_number_with_its_limit(int value, int findings, double? own)
    {
        var use = new KitUse { Kit = "shop", Name = "web", Options = { ["tenant"] = "blue" } };
        if (own is { } limit) use.Limits["queue"] = limit;
        var runner = new FakeRunner((_, _) => new ProcessResult(0, $"{value} jobs", ""));
        var watch = KitParts.Watches(Load(Shop, use), Runner(runner)).Single();

        Assert.That((await watch.ReadAsync(default)).Findings, Has.Count.EqualTo(findings));
        Assert.That(watch.Id, Is.EqualTo("kit:web:queue"));
        Assert.That(runner.Calls.Single().Arguments, Is.EqualTo(new[] { "queue", "blue" }));
    }

    [Test]
    public void An_exit_code_works_as_with_Nagios()
    {
        var place = new KitPlace(new KitUse { Name = "web" }, new Kit());
        var watch = new KitWatch(place, new KitMonitor { Name = "x", Title = "Mail", ExitCode = true, Run = ["check_mail"] }, Runner(new FakeRunner()));

        Assert.That(watch.Judge(new ProcessResult(0, "OK - 3 mails|mails=3", "")).Lines, Is.EqualTo(new[] { "web: Mail: OK - 3 mails" }));
        Assert.That(watch.Judge(new ProcessResult(2, "CRITICAL - stuck", "")).Findings.Single().Details, Is.EqualTo("CRITICAL - stuck"));
        Assert.Throws<ProcessFailedException>(() => watch.Judge(new ProcessResult(3, "UNKNOWN", "")));
    }

    [Test]
    public async Task An_action_takes_only_what_its_check_shows_now()
    {
        var runner = new FakeRunner((_, arguments) => new ProcessResult(0, arguments[0] == "jobs" ? "17|mail\n18|print" : "3", ""));
        var action = KitParts.Actions(Load(Shop), Runner(runner)).Single();
        Task<ActionPlan> Plan(string id) => action.PlanAsync(Arguments.Check(action.Parameters, Args.Of(("on", "web"), ("id", id))), new ActionContext(["7|mail"]), default);

        var plan = await Plan("17");
        Assert.That(plan.Preview, Does.Contain("shopctl drop --id=17"));
        Assert.That(plan.Estimate, Does.Contain("17|mail"));
        Assert.That(await plan.ExecuteAsync(default), Does.Contain("Waiting jobs: 3"));
        Assert.ThrowsAsync<RejectedException>(() => Plan("7"));
        Assert.ThrowsAsync<RejectedException>(() => Plan("17 --all"));
        Assert.ThrowsAsync<RejectedException>(() => Plan("17\n"));
    }

    [Test]
    public void Only_a_low_risk_runs_by_itself()
    {
        var settings = Load(Shop.Replace("\"risk\": \"low\"", "\"risk\": \"high\"", StringComparison.Ordinal));
        settings.Harness.Modes["shop_drop_job"] = "auto";
        Assert.That(SettingsCheck.Problems(settings), Has.Some.Contains("shop_drop_job cannot be auto"));

        using var harness = new Harness(KitParts.Actions(settings, Runner(new FakeRunner())), settings.Harness, new AuditLog(_folder.File("audit"), new FakeClock()), new FakeClock());
        Assert.That(harness.Mode("shop_drop_job"), Is.EqualTo(ActionMode.Ask));
    }

    [Test]
    [Platform("Linux")]
    public void A_kit_that_others_can_change_is_not_used()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = _folder.File("kits/shop.json", Shop);
        File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.OtherWrite);
        Assert.That(KitFiles.Read(Path.GetDirectoryName(file)!).Problems, Has.Some.Contains("can be changed by others"));
    }
}
