using System.Diagnostics;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Tests;

public class ServerActionTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => (_folder, _clock.Now) = (new TempFolder(), new FakeClock().Now);

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private static Task<ActionPlan> Plan(IServerAction action, string evidence = "", params (string, string)[] arguments) =>
        action.PlanAsync(Arguments.Check(action.Parameters, Args.Of(arguments)), new ActionContext([evidence]), default);

    private static AnyCommandAction AnyCommand(FakeRunner runner) => new(new AnyCommandSettings { Enabled = true }, new FreeRunner(runner));

    [Test]
    public async Task Any_command_is_shown_completely_and_always_asks()
    {
        const string Command = "find /srv -name '*.tmp' -mtime +7 -delete\necho done";
        var plan = await Plan(AnyCommand(new FakeRunner()), "", ("command", Command));

        Assert.That(plan.Preview, Does.EndWith("\n" + Command));
        using var harness = new Harness([AnyCommand(new FakeRunner())], new HarnessSettings { Modes = { ["run_command"] = "auto" } }, new AuditLog(_folder.File("audit"), _clock), _clock);
        Assert.That(harness.Mode("run_command"), Is.EqualTo(ActionMode.Ask));
        Assert.That(new HarnessSettings().AnyCommand.Enabled, Is.False);
    }

    [TestCase("echo \u202Egnp.exe")]
    [TestCase("echo\u00A0x")]
    [TestCase("echo \u200Bx")]
    [TestCase("rm /srv/\u0430.txt")]
    // The runner leaves out a test with this character in its name.
    [TestCase("echo \u001b[2K", TestName = "A_command_cannot_hide_anything(escape)")]
    [TestCase("echo a\rrm b")]
    public void A_command_cannot_hide_anything(string command) => Assert.ThrowsAsync<RejectedException>(async () =>
    {
        var plan = await Plan(AnyCommand(new FakeRunner()), "", ("command", command));
        // A lone return becomes a new line, which a person sees.
        if (plan.Preview.Contains("a\nrm b", StringComparison.Ordinal)) throw new RejectedException("visible");
    });

    [Test]
    public void Programs_outside_the_helper_get_their_arguments_unchanged()
    {
        Assert.That(FreeRunner.Arguments("shop", ["/bin/sh", "-c", "echo $HOME"], TimeSpan.FromMinutes(1), ["A=1"], systemd: true).TakeLast(5), Is.EqualTo(new[] { "--setenv=A=1", "--", "/bin/sh", "-c", "echo $$HOME" }));
        Assert.That(FreeRunner.Arguments("shop", ["x"], TimeSpan.FromMinutes(1), [], systemd: false), Is.EqualTo(new[] { "runuser", "-u", "shop", "--", "env", "x" }));
    }

    [TestCase(12, 0, 900)]
    [TestCase(3, 30, 1)]
    [TestCase(2, 59, 1)]
    [TestCase(5, 0, 1320)]
    public void A_reboot_waits_for_its_time(int hour, int minute, int expected) =>
        Assert.That(RebootServerAction.MinutesUntil(new TimeOnly(3, 0), new TimeOnly(5, 0), new DateTimeOffset(2026, 12, 25, hour, minute, 0, TimeSpan.Zero)), Is.EqualTo(expected));

    [Test]
    public async Task A_process_must_have_been_shown_and_must_not_be_needed()
    {
        using var victim = Process.Start(OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") { CreateNoWindow = true } : new ProcessStartInfo("sleep", "60"))!;
        var action = new EndProcessAction();
        var pid = ("pid", $"{victim.Id}");

        Assert.ThrowsAsync<RejectedException>(() => Plan(action, "nothing", pid));
        Assert.ThrowsAsync<RejectedException>(() => Plan(action, $"quibbon (pid {Environment.ProcessId})", ("pid", $"{Environment.ProcessId}")));
        var plan = await Plan(action, $"x (pid {victim.Id})", pid);
        Assert.That((await Plan(action, $"x (pid {victim.Id})", pid)).Preview, Is.EqualTo(plan.Preview));
        await plan.ExecuteAsync(default);
        Assert.That(victim.WaitForExit(5000), Is.True);
    }

    [Test]
    public async Task A_service_that_was_stopped_for_some_hours_starts_again()
    {
        var services = new FakeServices { State = ServiceState.Stopped };
        var path = Path.Combine(_folder.Path, "stopped.json");
        StoppedServices New() => new(services, path, new AuditLog(Path.Combine(_folder.Path, "audit"), _clock), _clock);
        var settings = new Settings { Monitor = { Services = ["shop", "sshd"] } };
        Assert.That(StopServiceAction.Choices(settings), Is.EqualTo(new[] { "shop" }));

        await (await Plan(new StopServiceAction(settings, New()), "", ("service", "shop"), ("hours", "2"))).ExecuteAsync(default);
        Assert.That((services.Stopped.Single(), New().Names.Single()), Is.EqualTo(("shop", "shop")));

        var after = New();
        _clock.Now = _clock.Now.AddHours(1);
        await after.CheckAsync(default);
        Assert.That(services.Restarted, Is.Empty);
        _clock.Now = _clock.Now.AddHours(1);
        await after.CheckAsync(default);
        Assert.That((services.Restarted.Single(), after.Names.Count), Is.EqualTo(("shop", 0)));
    }

    [Test]
    public async Task A_backup_must_leave_every_file()
    {
        // The files count from the real clock.
        var backup = new BackupSettings { Name = "shop", Path = _folder.Path, Files = ["db-*", "users-*"], Run = ["backup"] };
        var settings = new Settings { Monitor = { Backups = [backup] } };
        var write = new List<string> { "db-1" };
        var runner = new FakeRunner((_, _) =>
        {
            foreach (var name in write) File.WriteAllText(Path.Combine(_folder.Path, name), "x");
            return new ProcessResult(0, "", "");
        });
        var action = new RunBackupAction(settings, new FreeRunner(runner), TimeProvider.System);

        var plan = await Plan(action, "", ("backup", "shop"));
        Assert.That(Assert.ThrowsAsync<ActionFailedException>(() => plan.ExecuteAsync(default))!.Message, Does.Contain("users-*"));
        write.Add("users-1");
        Assert.That(await plan.ExecuteAsync(default), Does.Contain("users-1"));
    }

    [Test]
    public void Web_servers_are_known_by_their_names() => Assert.That(new[] { "nginx", "docker:shop-nginx-1", "docker:shop-web-1", "postgresql", "shop-nginx-logs" }.Select(ServiceReloader.CanReload),
        Is.EqualTo(OperatingSystem.IsWindows() ? new[] { false, false, false, false, false } : [true, true, false, false, false]));
}
