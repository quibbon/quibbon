using System.Net;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Tests;

public class ActionTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private AuditLog Audit => new(Path.Combine(_folder.Path, "audit.jsonl"), _clock);

    private Harness Harness(HarnessSettings settings, params IServerAction[] actions) => new(actions, settings, Audit, _clock);

    private static async Task<ActionResult> RunAsync(Harness harness, string action, Dictionary<string, string> arguments, params string[] evidence)
    {
        var context = new ActionContext(evidence);
        var plan = await harness.PlanAsync(action, arguments, context, default);
        return await harness.ExecuteAsync(action, arguments, plan.Preview, context, "test", default);
    }

    private static HarnessSettings Live() => new() { DryRun = false };

    // ---- The harness ----

    [Test]
    public void Only_known_actions_with_known_arguments_are_accepted()
    {
        var settings = new Settings { Monitor = { Services = ["nginx"] } };
        var harness = Harness(Live(), new RestartServiceAction(settings, new FakeServices()));
        Task Plan(string name, Dictionary<string, string> arguments) => harness.PlanAsync(name, arguments, new ActionContext([]), default);

        Assert.That(() => Plan("run_command", Args.Of(("command", "rm -rf /"))), Throws.TypeOf<RejectedException>());
        Assert.That(() => Plan("restart_service", Args.Of(("service", "sshd"))), Throws.TypeOf<RejectedException>());
        Assert.That(() => Plan("restart_service", Args.Of()), Throws.TypeOf<RejectedException>());
        Assert.That(() => Plan("restart_service", Args.Of(("service", "nginx"), ("then", "reboot"))), Throws.TypeOf<RejectedException>());
        Assert.That(() => Plan("restart_service", Args.Of(("service", "nginx"))), Throws.Nothing);
    }

    [Test]
    public void An_action_that_is_off_does_not_exist()
    {
        var settings = Live();
        settings.Modes["restart_service"] = "off";
        var harness = Harness(settings, new RestartServiceAction(new Settings { Monitor = { Services = ["nginx"] } }, new FakeServices()));

        Assert.That(harness.Available, Is.Empty);
        Assert.That(() => harness.PlanAsync("restart_service", Args.Of(("service", "nginx")), new ActionContext([]), default), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public void The_dashboard_chooses_modes_within_the_limits_of_the_settings_file()
    {
        var file = Path.Combine(_folder.Path, "modes.json");
        var settings = Live();
        settings.Modes["block_address"] = "off";
        var here = new Settings { Monitor = { Services = ["nginx"] } };
        using var blocks = new BlockList(new FakeFirewall(), Path.Combine(_folder.Path, "blocks.json"), Audit, _clock);
        IServerAction[] actions = [new RestartServiceAction(here, new FakeServices()), new StopServiceAction(here, new StoppedServices(new FakeServices(), Path.Combine(_folder.Path, "stopped.json"), Audit, _clock)), new BlockAddressAction(settings.Firewall, blocks, new NeverBlock([]))];
        Harness Open() => new(actions, settings, Audit, _clock, new ActionModes(file));
        var harness = Open();
        var nginx = Args.Of(("service", "nginx"));

        Assert.That(harness.TryTakeAutomaticRun("restart_service", nginx), Is.False);
        harness.Choose("restart_service", ActionMode.Auto, "ale");
        Assert.That(harness.TryTakeAutomaticRun("restart_service", nginx), Is.True);
        Assert.That(Open().Mode("restart_service"), Is.EqualTo(ActionMode.Auto), "after a restart");
        Assert.That(File.ReadAllText(Path.Combine(_folder.Path, "audit.jsonl")), Does.Contain("mode_changed").And.Contain("ale"));

        harness.Choose("restart_service", ActionMode.Off, "ale");
        Assert.That(harness.Available.Select(a => a.Name), Is.EqualTo(new[] { "stop_service" }));
        Assert.That(harness.Choices.Select(c => (c.Name, c.Mode, c.AlwaysAsks, c.IsFixed)), Is.EqualTo(new[] { ("restart_service", ActionMode.Off, false, false), ("stop_service", ActionMode.Ask, true, false), ("block_address", ActionMode.Off, false, true) }));
        harness.Choose("restart_service", ActionMode.Ask, "ale");
        Assert.That(harness.Mode("restart_service"), Is.EqualTo(ActionMode.Ask));

        Assert.That(() => harness.Choose("stop_service", ActionMode.Auto, "ale"), Throws.TypeOf<RejectedException>());
        Assert.That(() => harness.Choose("block_address", ActionMode.Ask, "ale"), Throws.TypeOf<RejectedException>());
        Assert.That(() => harness.Choose("nothing", ActionMode.Ask, "ale"), Throws.TypeOf<RejectedException>());

        harness.Choose("restart_service", ActionMode.Auto, "ale");
        settings.ChangeOnDashboard = false;
        Assert.That(harness.Mode("restart_service"), Is.EqualTo(ActionMode.Ask), "The settings file does not allow it any more.");
        Assert.That(() => harness.Choose("restart_service", ActionMode.Off, "ale"), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public async Task A_dry_run_changes_nothing()
    {
        var services = new FakeServices();
        var harness = Harness(new HarnessSettings(), new RestartServiceAction(new Settings { Monitor = { Services = ["nginx"] } }, services));

        var result = await RunAsync(harness, "restart_service", Args.Of(("service", "nginx")));

        Assert.That(result.Succeeded, Is.True);
        Assert.That(services.Restarted, Is.Empty);
    }

    [Test]
    public void Automatic_runs_are_limited_per_hour()
    {
        var settings = Live();
        settings.Modes["a"] = "auto";
        settings.MaxAutoPerHour = 2;
        var harness = Harness(settings);

        Assert.That(harness.TryTakeAutomaticRun("other", Args.Of()), Is.False);
        Assert.That(new[] { harness.TryTakeAutomaticRun("a", Args.Of()), harness.TryTakeAutomaticRun("a", Args.Of()), harness.TryTakeAutomaticRun("a", Args.Of()) }, Is.EqualTo(new[] { true, true, false }));
        _clock.Now += TimeSpan.FromHours(1);
        Assert.That(harness.TryTakeAutomaticRun("a", Args.Of()), Is.True);
    }

    // ---- Cleaning up ----

    [Test]
    public async Task Cleanup_deletes_only_old_matching_files()
    {
        var old = _folder.File("logs/a.log.1", ageDays: 10);
        var nested = _folder.File("logs/sub/b.log.1", ageDays: 10);
        var recent = _folder.File("logs/c.log.1", ageDays: 1);
        var other = _folder.File("logs/data.db", ageDays: 100);
        var outside = _folder.File("outside.log.1", ageDays: 100);
        var settings = Live();
        settings.Cleanup.Add(new CleanupTarget { Name = "logs", Path = Path.Combine(_folder.Path, "logs"), Pattern = "*.log.*", OlderThanDays = 7, Recursive = true });

        var result = await RunAsync(Harness(settings, new CleanDiskAction(settings, _clock)), "clean_disk", Args.Of(("target", "logs")));

        Assert.That(result.Succeeded, Is.True, result.Message);
        Assert.That(new[] { old, nested, recent, other, outside }.Select(File.Exists), Is.EqualTo(new[] { false, false, true, true, true }));
    }

    [Test]
    public void Cleanup_does_not_follow_a_link()
    {
        var target = _folder.File("precious/x.log.1", ageDays: 100);
        var root = Directory.CreateDirectory(Path.Combine(_folder.Path, "logs")).FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), Path.GetDirectoryName(target)!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore("Links need extra rights on this machine.");
        }

        var settings = Live();
        settings.Cleanup.Add(new CleanupTarget { Name = "logs", Path = root, Pattern = "*", Recursive = true });

        Assert.That(() => new CleanDiskAction(settings, _clock).PlanAsync(Arguments.Check([new("target", "")], Args.Of(("target", "logs"))), new ActionContext([]), default), Throws.TypeOf<RejectedException>());
        Assert.That(File.Exists(target), Is.True);
    }

    [Test]
    public void Cleanup_does_not_follow_a_link_that_comes_while_it_runs()
    {
        var precious = _folder.File("precious/x.gz", ageDays: 100);
        var mine = _folder.File("logs/app/x.gz", ageDays: 100);
        _folder.File("logs/first.gz", ageDays: 100);
        var app = Path.GetDirectoryName(mine)!;
        var swapped = false;

        // The owner of the folder waits until its file was found, and puts a link in the place of the folder.
        var result = OldFiles.Delete(Path.Combine(_folder.Path, "logs"), recursive: true, f => f.Name.EndsWith(".gz", StringComparison.Ordinal), default, name =>
        {
            if (name != "x.gz" || swapped) return;
            swapped = true;
            Directory.Move(app, $"{app}.old");
            LinkFolder(app, Path.GetDirectoryName(precious)!);
        });

        // Only the link, which would get in the way of removing the test folder.
        if (swapped) Directory.Delete(app);
        Assert.That(swapped, Is.True);
        Assert.That(File.Exists(precious), Is.True, $"{result}");
        Assert.That(result.Count, Is.GreaterThanOrEqualTo(1), "the others are deleted");
    }

    /// <summary>On Windows a junction, which needs no rights.</summary>
    private static void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.That(made.ExitCode, Is.Zero);
    }

    // ---- Application settings ----

    private static AppSetting Workers(string file) => new() { Name = "workers", File = file, Match = @"^\s*workers\s+(?<value>\d+);", Allowed = "[0-9]+", Min = 1, Max = 64 };

    [Test]
    public void One_value_in_a_text_file_is_replaced()
    {
        const string text = "# workers 1;\r\nworkers 4;\r\nuser www;\r\n";

        Assert.That(ConfigEditor.Replace(Workers("f"), text, "8"), Is.EqualTo("# workers 1;\r\nworkers 8;\r\nuser www;\r\n"));
        foreach (var bad in new[] { "0", "65", "8; include /tmp/x", "8\nuser root", "" })
            Assert.That(() => ConfigEditor.Replace(Workers("f"), text, bad), Throws.TypeOf<RejectedException>(), bad);
        Assert.That(() => ConfigEditor.Replace(Workers("f"), text + "workers 5;", "8"), Throws.TypeOf<RejectedException>(), "ambiguous");
    }

    [Test]
    public void One_value_in_a_json_file_is_replaced_with_the_same_type()
    {
        var level = new AppSetting { Name = "level", File = "f", JsonPath = "Log.Level", Allowed = ".*" };
        var size = new AppSetting { Name = "size", File = "f", JsonPath = "Size", Allowed = ".*" };
        const string text = """{ "Log": { "Level": "Debug" }, "Size": 5 }""";

        Assert.That(ConfigEditor.Read(level, ConfigEditor.Replace(level, text, "a\", \"Admin\": \"b")), Is.EqualTo("a\", \"Admin\": \"b"), "it stays one text value");
        Assert.That(ConfigEditor.Replace(size, text, "7"), Does.Contain("\"Size\": 7"));
        Assert.That(() => ConfigEditor.Replace(size, text, "many"), Throws.TypeOf<RejectedException>());
        Assert.That(() => ConfigEditor.Read(level, "{}"), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public async Task A_failed_check_or_restart_puts_the_old_file_back()
    {
        var file = _folder.File("app.conf", "workers 4;\n");
        var setting = Workers(file);
        setting.Validate = ["app", "-t"];
        setting.RestartService = "app";
        var settings = new Settings { Harness = { DryRun = false, AppSettings = [setting] } };
        var services = new FakeServices();
        var checkOk = true;
        var runner = new FakeRunner((_, _) => new ProcessResult(checkOk ? 0 : 1, "", "bad"));
        var harness = Harness(settings.Harness, new ChangeAppSettingAction(settings, services, runner, Path.Combine(_folder.Path, "backups"), _clock));
        Task<ActionResult> Change() => RunAsync(harness, "change_app_setting", Args.Of(("setting", "workers"), ("value", "8")));

        checkOk = false;
        Assert.That((await Change()).Succeeded, Is.False);
        Assert.That(File.ReadAllText(file), Is.EqualTo("workers 4;\n"));
        Assert.That(services.Restarted, Is.Empty);

        (checkOk, services.FailWith) = (true, "crashed");
        Assert.That((await Change()).Succeeded, Is.False);
        Assert.That(File.ReadAllText(file), Is.EqualTo("workers 4;\n"));
        Assert.That(services.Restarted, Has.Count.EqualTo(2), "once with the new file, once with the old");

        services.FailWith = null;
        Assert.That((await Change()).Succeeded, Is.True);
        Assert.That(File.ReadAllText(file), Is.EqualTo("workers 8;\n"));
        Assert.That(Directory.GetFiles(Path.Combine(_folder.Path, "backups")).Select(File.ReadAllText), Has.All.EqualTo("workers 4;\n"));
    }

    [Test]
    public async Task An_approval_does_not_cover_a_file_that_changed_since()
    {
        var file = _folder.File("app.conf", "workers 4;\n");
        var settings = new Settings { Harness = { DryRun = false, AppSettings = [Workers(file)] } };
        var harness = Harness(settings.Harness, new ChangeAppSettingAction(settings, new FakeServices(), new FakeRunner(), _folder.Path, _clock));
        var arguments = Args.Of(("setting", "workers"), ("value", "8"));
        var plan = await harness.PlanAsync("change_app_setting", arguments, new ActionContext([]), default);

        File.WriteAllText(file, "workers 32;\n");
        var result = await harness.ExecuteAsync("change_app_setting", arguments, plan.Preview, new ActionContext([]), "test", default);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(File.ReadAllText(file), Is.EqualTo("workers 32;\n"));
    }

    // ---- Custom actions ----

    [Test]
    public async Task A_custom_action_fills_values_into_fixed_arguments()
    {
        var runner = new FakeRunner();
        var harness = Harness(Live(), new CustomCommandAction(new CustomAction
        {
            Name = "shrink",
            Command = ["journalctl", "--vacuum-size={mb}M"],
            Parameters = [new CustomParameter { Name = "mb", Allowed = "[0-9]+|a b" }],
        }, runner));

        Assert.That(() => RunAsync(harness, "shrink", Args.Of(("mb", "1 --rotate"))), Throws.TypeOf<RejectedException>());
        await RunAsync(harness, "shrink", Args.Of(("mb", "a b")));

        Assert.That(runner.Calls.Single().Arguments, Is.EqualTo(new[] { "--vacuum-size=a bM" }), "still one argument");
    }

    // ---- Firewall ----

    private BlockList Blocks(FakeFirewall firewall) => new(firewall, Path.Combine(_folder.Path, "blocks.json"), Audit, _clock);

    [Test]
    public async Task Only_a_seen_public_address_is_blocked()
    {
        var firewall = new FakeFirewall();
        using var blocks = Blocks(firewall);
        var action = new BlockAddressAction(new FirewallSettings { MaxBlockHours = 48 }, blocks, new NeverBlock(["198.51.100.0/24"]));
        var harness = Harness(Live(), action);
        const string evidence = "203.0.113.9: 900 requests, 198.51.100.7, 10.0.0.5, 127.0.0.1, 1203.0.113.99";
        Task<ActionResult> Block(string address, string hours = "2") => RunAsync(harness, "block_address", Args.Of(("address", address), ("hours", hours)), evidence);

        foreach (var bad in new[] { "198.51.100.7", "10.0.0.5", "127.0.0.1", "8.8.8.8", "203.0.113.0/24", "3405803785", "::ffff:203.0.113.9", "203.0.113.9 " })
            Assert.That(() => Block(bad), Throws.TypeOf<RejectedException>(), bad);
        Assert.That(() => Block("203.0.113.9", "49"), Throws.TypeOf<RejectedException>());

        Assert.That((await Block("203.0.113.9")).Succeeded, Is.True);
        Assert.That(firewall.Blocked, Is.EquivalentTo(new[] { "203.0.113.9" }));
    }

    [Test]
    public void An_address_is_only_seen_as_a_whole()
    {
        Assert.That(BlockAddressAction.Mentions("from 1.2.3.4: x", "1.2.3.4"), Is.True);
        Assert.That(BlockAddressAction.Mentions("from 1.2.3.4.", "1.2.3.4"), Is.True);
        Assert.That(BlockAddressAction.Mentions("from 11.2.3.4", "1.2.3.4"), Is.False);
        Assert.That(BlockAddressAction.Mentions("from 1.2.3.45", "1.2.3.4"), Is.False);
        Assert.That(BlockAddressAction.Mentions("from 2001:db8::1:2", "2001:db8::1"), Is.False);
        Assert.That(BlockAddressAction.Mentions("2001:db8::1: 5 requests", "2001:db8::1"), Is.True);
    }

    [Test]
    public async Task Blocks_survive_a_restart_and_end_on_time()
    {
        using (var before = Blocks(new FakeFirewall())) await before.BlockAsync(IPAddress.Parse("203.0.113.9"), TimeSpan.FromHours(2), default);

        var firewall = new FakeFirewall();
        using var blocks = Blocks(firewall);
        await blocks.RestoreAsync(default);
        Assert.That(firewall.Blocked, Has.Count.EqualTo(1));

        _clock.Now += TimeSpan.FromHours(2);
        await blocks.RemoveExpiredAsync(default);
        Assert.That(firewall.Blocked, Is.Empty);
        Assert.That(blocks.Active, Is.Empty);
    }

    [Test]
    public void A_refused_block_is_not_remembered()
    {
        using var blocks = Blocks(new FakeFirewall { Refuse = true });

        Assert.That(() => blocks.BlockAsync(IPAddress.Parse("203.0.113.9"), TimeSpan.FromHours(2), default), Throws.TypeOf<ActionFailedException>());
        Assert.That(blocks.Active, Is.Empty);
    }

    [Test]
    public async Task Without_a_firewall_no_block_is_offered_or_remembered()
    {
        var firewall = new FakeFirewall();
        using var blocks = Blocks(firewall);
        var harness = Harness(Live(), new BlockAddressAction(new FirewallSettings(), blocks, new NeverBlock([])));
        var before = await blocks.BlockAsync(IPAddress.Parse("203.0.113.8"), TimeSpan.FromHours(2), default);

        firewall.IsMissing = true;
        Assert.That(() => blocks.BlockAsync(IPAddress.Parse("203.0.113.9"), TimeSpan.FromHours(2), default), Throws.TypeOf<Quibbon.Platform.ProcessFailedException>());
        Assert.That(() => blocks.BlockAsync(IPAddress.Parse("203.0.113.8"), TimeSpan.FromHours(9), default), Throws.TypeOf<Quibbon.Platform.ProcessFailedException>());
        Assert.That(blocks.Active, Is.EqualTo(new[] { before }), "the earlier block stays as it was");
        using (var after = Blocks(firewall)) Assert.That(after.Active, Is.EqualTo(new[] { before }), "also in the file");
        Assert.That(() => RunAsync(harness, "block_address", Args.Of(("address", "203.0.113.9")), "203.0.113.9"), Throws.TypeOf<RejectedException>().With.Message.EqualTo("not installed"));
    }
}
