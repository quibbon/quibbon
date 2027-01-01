using System.Text;
using System.Xml.Linq;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Tests;

public class WindowsActionTests
{
    private const string Update = "5d1c2a3e-0000-0000-0000-000000000001", Other = "5d1c2a3e-0000-0000-0000-000000000002";
    private const string Failed = """{"services":[{"name":"ShopWorker","title":"Shop","code":1067,"own":0}],"tasks":[{"name":"\\Backup","code":1,"at":"2026-12-27T02:00:00Z"}]}""";
    private const string IisConfig = """
        <configuration><system.applicationHost><applicationPools><add name="Shop" /><add name="Old" autoStart="false" /></applicationPools>
          <sites><site name="Shop" id="1"><application path="/" applicationPool="Shop" /><application path="/old" applicationPool="Old" /></site></sites></system.applicationHost></configuration>
        """;
    private static readonly string Svchost = Path.Combine(Environment.SystemDirectory, "svchost.exe");

    private TempFolder _folder = null!;
    private FakeClock _clock = null!;
    private AuditLog _audit = null!;
    private KnownAccess _known = null!;

    [SetUp]
    public void SetUp()
    {
        (_folder, _clock) = (new TempFolder(), new FakeClock());
        (_audit, _known) = (new AuditLog(Path.Combine(_folder.Path, "audit"), _clock), new KnownAccess(Path.Combine(_folder.Path, "known.json")));
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private static async Task<ActionPlan> Plan(IServerAction action, params (string Name, string Value)[] given) => await action.PlanAsync(Arguments.Check(action.Parameters, given.ToDictionary(g => g.Name, g => g.Value)), new ActionContext([]), default);

    private static string ScriptOf(IReadOnlyList<string> arguments) => Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1]));

    private ServerChanges Changes(IProcessRunner runner) => new(runner, new FreeRunner(runner), new DockerClient(new HttpClient()), _audit, _clock, Path.Combine(_folder.Path, "changes.json"), onWindows: true);

    [Test]
    public async Task Only_the_updates_that_somebody_saw_are_installed()
    {
        var result = """{"installed":1,"reboot":true,"problems":[]}""";
        var runner = new FakeRunner((_, arguments) => new ProcessResult(0, ScriptOf(arguments).Contains("CreateUpdateInstaller", StringComparison.Ordinal) ? result
            : $$"""{"updates":[{"id":"{{Update}}","title":"KB2 Cumulative Update","person":false},{"id":"{{Other}}","title":"KB1 With a question","person":true}]}""", ""));
        var action = new InstallWindowsUpdatesAction(new WindowsUpdates(new WindowsShell(runner)));
        var plan = await Plan(action);
        Assert.That(plan.Preview, Does.StartWith("Install 1 security updates of Windows.").And.Contain("does not reboot").And.Contain("\nKB2 Cumulative Update\nThese ask something"));
        Assert.That(runner.Calls, Has.Count.EqualTo(1), "a plan changes nothing");
        Assert.That(await plan.ExecuteAsync(default), Is.EqualTo("1 of 1 security updates are installed. The server needs a reboot for some of them."));
        Assert.That(runner.Environments[^1]!["QUIBBON_UPDATES"], Is.EqualTo(Update));
        result = """{"installed":0,"reboot":false,"problems":["KB2 failed with code 0x80070005."]}""";
        Assert.That(() => plan.ExecuteAsync(default), Throws.TypeOf<ActionFailedException>().With.Message.Contains("0x80070005"));
        Assert.That(() => Plan(new InstallWindowsUpdatesAction(new WindowsUpdates(WindowsHealthTests.Answers("""{"updates":[]}""")))), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public async Task A_failed_task_or_service_is_started_again()
    {
        var result = """{"started":true,"running":false,"code":0}""";
        var runner = new FakeRunner((_, arguments) => new ProcessResult(0, ScriptOf(arguments).Contains("Start-ScheduledTask", StringComparison.Ordinal) ? result : Failed, ""));
        var (shell, services) = (new WindowsShell(runner), new FakeServices());
        var action = new StartFailedOnWindowsAction(new WindowsFailures(shell), shell, services);
        var plan = await Plan(action, ("unit", @"task:\Backup"));
        Assert.That(await plan.ExecuteAsync(default), Is.EqualTo(@"\Backup was started and is done."));
        Assert.That(runner.Environments[^1]!["QUIBBON_TASK"], Is.EqualTo(@"\Backup"));
        result = """{"started":true,"running":true,"code":267009}""";
        Assert.That(await plan.ExecuteAsync(default), Does.Contain("still runs"));
        result = """{"started":true,"running":false,"code":2147942402}""";
        Assert.That(() => plan.ExecuteAsync(default), Throws.TypeOf<ActionFailedException>().With.Message.Contains("0x80070002"));
        result = """{"started":false,"running":false,"code":1}""";
        Assert.That(() => plan.ExecuteAsync(default), Throws.TypeOf<ActionFailedException>().With.Message.Contains("did not start"));

        Assert.That(await (await Plan(action, ("unit", "ShopWorker"))).ExecuteAsync(default), Does.Contain("is running"));
        Assert.That(services.Restarted, Is.EqualTo(new[] { "ShopWorker" }));
        foreach (var name in new[] { "Spooler", @"task:\Other", @"task:\Microsoft\Windows\Defrag" }) Assert.That(() => Plan(action, ("unit", name)), Throws.TypeOf<RejectedException>(), name);
    }

    [Test]
    public async Task An_application_pool_starts_again()
    {
        string state = "Stopped", after = "Started";
        var runner = new FakeRunner((_, arguments) =>
        {
            if (arguments[0] == "start") state = after;
            return new ProcessResult(0, $"""<appcmd><APPPOOL APPPOOL.NAME="Shop" state="{state}" /><APPPOOL APPPOOL.NAME="Old" state="Stopped" /></appcmd>""", "");
        });
        var action = new RestartAppPoolAction(runner, () => XDocument.Parse(IisConfig));
        var plan = await Plan(action, ("pool", "shop"));
        Assert.That(plan.Preview, Is.EqualTo("Start the application pool Shop of IIS, which has stopped."));
        Assert.That(runner.Calls.Select(c => c.Arguments[0]), Is.EqualTo(new[] { "list" }), "a plan changes nothing");
        Assert.That(await plan.ExecuteAsync(default), Is.EqualTo("The application pool Shop runs."));
        Assert.That(runner.Calls[1].Arguments, Is.EqualTo(new[] { "start", "apppool", "/apppool.name:Shop" }));
        Assert.That((await Plan(action, ("pool", "Shop"))).Preview, Does.StartWith("Give the application pool Shop of IIS a new process."));
        (state, after) = ("Stopped", "Stopped");
        Assert.That(async () => await (await Plan(action, ("pool", "Shop"))).ExecuteAsync(default), Throws.TypeOf<ActionFailedException>().With.Message.Contains("stopped again"));
        Assert.That(() => Plan(action, ("pool", "Old")), Throws.TypeOf<RejectedException>().With.Message.Contains("on purpose"));
        Assert.That(() => Plan(action, ("pool", "/?")), Throws.TypeOf<RejectedException>().With.Message.Contains("no application pool"));
    }

    [Test]
    public async Task An_account_is_locked_and_opened_again()
    {
        const string People = """
            {"users":[{"name":"Administrator","sid":"S-1-5-21-1-2-3-500","on":true,"password":true},{"name":"bob","sid":"S-1-5-21-1-2-3-1005","on":true,"password":true},{"name":"Gast","sid":"S-1-5-21-1-2-3-501","on":false,"password":false}],
             "groups":[{"id":"S-1-5-32-544","name":"Administratoren","members":[{"path":"WinNT://WORKGROUP/WEB1/Administrator","sid":"S-1-5-21-1-2-3-500"},{"path":"WinNT://S-1-5-21-9-9-9-1107","sid":"S-1-5-21-9-9-9-1107"}MORE]}]}
            """;
        var (more, works) = ("", true);
        var runner = new FakeRunner((_, _) => new ProcessResult(0, People.Replace("MORE", more, StringComparison.Ordinal), ""));
        using var changes = Changes(new FakeRunner((_, _) => new ProcessResult(0, works ? """{"found":true,"on":false}""" : """{"found":true,"on":true}""", "")));
        var action = new LockAccountAction(new WindowsAccess(new WindowsShell(runner), programData: _folder.Path), changes, _known);

        Assert.That((await Plan(action, ("account", "bob"))).Preview, Does.StartWith("Lock the account bob."));
        Assert.That(() => Plan(action, ("account", "Administrator")), Throws.TypeOf<RejectedException>().With.Message.Contains("last administrator"), "a deleted account of the domain does not count");
        Assert.That(() => Plan(action, ("account", "Gast")), Throws.TypeOf<RejectedException>().With.Message.Contains("locked already"));
        more = """,{"path":"WinNT://CORP/Domain Admins","sid":"S-1-5-21-9-9-9-512"}""";
        Assert.That(() => Plan(action, ("account", @"CORP\Domain Admins")), Throws.TypeOf<RejectedException>().With.Message.Contains("domain"));
        var plan = await Plan(action, ("account", "Administrator"));
        Assert.That(await plan.ExecuteAsync(default), Does.StartWith("Administrator is locked."));
        var change = changes.All.Single();
        works = false;
        Assert.That(await changes.UndoAsync(change.Id, "ale", default), Is.True);
        Assert.That(changes.All, Is.Empty);
        Assert.That(async () => await plan.ExecuteAsync(default), Throws.TypeOf<ActionFailedException>(), "Windows left it on");
        Assert.That(changes.All, Is.Empty);
    }

    [Test]
    public async Task A_port_is_closed_with_one_rule()
    {
        const string Ports = """{"ports":[{"address":"0.0.0.0","port":3390,"program":"svchost","path":"SVC","services":["TermService"]},{"address":"0.0.0.0","port":5985,"program":"System","path":"System","services":[]},{"address":"0.0.0.0","port":5089,"program":"quibbon","path":"C:\\q.exe","services":["quibbon"]},{"address":"0.0.0.0","port":8080,"program":"shop","path":"C:\\shop.exe","services":["Shop"]}]}""";
        var rules = new HashSet<string>();
        var runner = new FakeRunner((_, arguments) =>
        {
            if (arguments[2] == "show") return new ProcessResult(rules.Contains(arguments[4]) ? 0 : 1, "", "");
            return new ProcessResult((arguments[2] == "add" ? rules.Add(arguments[4]) : rules.Remove(arguments[4])) ? 0 : 1, "", "");
        });
        using var changes = Changes(runner);
        var access = new WindowsAccess(WindowsHealthTests.Answers(Ports.Replace("SVC", Svchost.Replace(@"\", @"\\", StringComparison.Ordinal), StringComparison.Ordinal)), () => new WindowsWall([new WallProfile("Public", true, true, true)], []), _folder.Path);
        var action = new ClosePortAction(new Settings(), access, changes, _known, new FakeFirewall());
        foreach (var port in new[] { "3390", "5985", "5089" }) Assert.That(() => Plan(action, ("port", port)), Throws.TypeOf<RejectedException>().With.Message.Contains("needed"), port);

        await (await Plan(action, ("port", "8080"))).ExecuteAsync(default);
        Assert.That(runner.Calls[^1].Arguments, Is.EqualTo(new[] { "advfirewall", "firewall", "add", "rule", "name=quibbon-close-8080", "dir=in", "action=block", "protocol=TCP", "localport=8080", "profile=any" }));
        await changes.RestoreAsync(default);
        Assert.That(rules, Has.Count.EqualTo(1), "after a restart it is not added twice");
        await changes.UndoAsync(changes.All.Single().Id, "ale", default);
        Assert.That(rules, Is.Empty);
    }

    /// <summary>The scripts that change something only run on a server, so here Windows only reads them for mistakes.</summary>
    [Test]
    public async Task The_scripts_have_no_mistakes()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("There is no Windows PowerShell here.");
        var scripts = new List<string>();
        var runner = new FakeRunner((_, arguments) =>
        {
            scripts.Add(ScriptOf(arguments));
            return new ProcessResult(0, scripts[^1].Contains("LastTaskResult -ne 0", StringComparison.Ordinal) ? Failed : """{"installed":1,"started":true,"code":0,"found":true,"on":false}""", "");
        });
        var shell = new WindowsShell(runner);
        await new WindowsUpdates(shell).InstallAsync([new WindowsUpdate(Update, "KB1")], default);
        await (await Plan(new StartFailedOnWindowsAction(new WindowsFailures(shell), shell, new FakeServices()), ("unit", @"task:\Backup"))).ExecuteAsync(default);
        using var changes = Changes(runner);
        await changes.MakeAsync(ChangeKind.LockedAccount, "bob", "bob", [], default);
        foreach (var script in scripts)
        {
            var file = _folder.File($"{Guid.NewGuid():N}.ps1", script);
            var result = await new WindowsShell(new ProcessRunner()).AskAsync("""
                $tokens = $null; $errors = $null; [void][Management.Automation.Language.Parser]::ParseFile($env:QUIBBON_FILE, [ref]$tokens, [ref]$errors); @{ errors = @($errors | ForEach-Object { "$($_.Message)" }) }
                """, TimeSpan.FromSeconds(30), default, new Dictionary<string, string> { ["QUIBBON_FILE"] = file });
            Assert.That(WindowsShell.ListOf(result, "errors").Select(e => e.ToString()), Is.Empty, script);
        }
    }
}
