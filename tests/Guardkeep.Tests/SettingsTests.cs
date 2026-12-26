using System.Runtime.CompilerServices;
using Guardkeep.Kits;
using Microsoft.Extensions.Configuration;

namespace Guardkeep.Tests;

public class SettingsTests
{
    private static string Repository([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));

    private static Settings Load(string path) => new ConfigurationBuilder().AddJsonFile(path).Build().Get<Settings>(o => o.ErrorOnUnknownConfiguration = true)!;

    [Test]
    public void The_example_for_this_system_is_valid()
    {
        var settings = Load(Path.Combine(Repository(), "deploy", OperatingSystem.IsWindows() ? "guardkeep.windows.json" : "guardkeep.linux.json"));

        Assert.That(KitFiles.Load(settings, "none"), Is.Empty);
        Assert.That(SettingsCheck.Problems(settings), Is.Empty);
        Assert.That(settings.Harness.DryRun, Is.True);
        Assert.That(settings.Harness.AppSettings, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_misspelled_name_is_an_error()
    {
        using var folder = new TempFolder();
        var path = folder.File("guardkeep.json", """{ "harness": { "dryrunn": false } }""");

        Assert.That(() => Load(path), Throws.InvalidOperationException);
    }

    private static Settings Valid() => new() { Llm = { Model = "m" } };

    [Test]
    public void The_defaults_with_a_model_are_valid() => Assert.That(SettingsCheck.Problems(Valid()), Is.Empty);

    [Test]
    public void Mistakes_are_found()
    {
        void Finds(string part, Action<Settings> change)
        {
            var settings = Valid();
            change(settings);
            Assert.That(SettingsCheck.Problems(settings), Has.Some.Contains(part));
        }

        var folder = Path.GetTempPath();
        Finds("plain HTTP", s => s.Dashboard.Url = "http://0.0.0.0:5088");
        foreach (var account in (string[])["", "root", "-x", "a b"]) Finds("terminal.account", s => s.Terminal = new TerminalSettings { Enabled = true, Account = account });
        Finds("terminal: not together", s => (s.Terminal, s.Dashboard.AllowInsecureHttp) = (new TerminalSettings { Enabled = true, Account = "shop" }, true));
        Finds("not a valid name for a service", s => s.Monitor.Services.Add("--force"));
        Finds("whole drive", s => s.Harness.Cleanup.Add(new CleanupTarget { Name = "all", Path = Path.GetPathRoot(folder)!, Pattern = "*" }));
        Finds("file name pattern", s => s.Harness.Cleanup.Add(new CleanupTarget { Name = "up", Path = folder, Pattern = "../*" }));
        Finds("must be ask, auto or off", s => s.Harness.Modes["restart_service"] = "always");
        Finds("cannot take parameters", s => s.Harness.Custom.Add(new CustomAction { Name = "batch", Command = ["x.cmd", "{a}"], Parameters = [new CustomParameter { Name = "a", Allowed = ".*" }] }));
        Finds("no matching parameter", s => s.Harness.Custom.Add(new CustomAction { Name = "odd", Command = ["x", "{a}"] }));
        Finds("allowed regular expression", s => s.Harness.Custom.Add(new CustomAction { Name = "open", Command = ["x", "{a}"], Parameters = [new CustomParameter { Name = "a" }] }));
        Finds("group named value", s => s.Harness.AppSettings.Add(new AppSetting { Name = "s", File = Path.Combine(folder, "f"), Match = "x", Allowed = "x" }));
        Finds("fleet.hub must be", s => s.Fleet.Hub = "https://hub.example.com");
        Finds("this is the id of the hub", s => (s.Fleet.Hub, s.Devices) = (new string('a', 64), [new DeviceSettings { Name = "pc", Id = new string('a', 64) }]));
        Finds("viewer on the PC shows", s => s.Devices.Add(new DeviceSettings { Name = "pc", Id = "x" }));
        Finds("dashboard.url with http", s => (s.Dashboard.Url, s.Devices) = ("https://127.0.0.1:1", [new DeviceSettings { Name = "pc", Id = new string('a', 64) }]));
        Finds("fleet.access", s => s.Fleet.Access = "all");
        Finds("exactly one of everyMinutes and at", s => s.Automations.Add(new AutomationSettings { Name = "a", Task = "t" }));
        Finds("must be a time", s => s.Automations.Add(new AutomationSettings { Name = "a", Task = "t", At = "3am" }));
        Finds("kind must be one of", s => s.Automations.Add(new AutomationSettings { Name = "a", Kind = "backup", At = "03:00" }));
        Finds("set kind or task", s => s.Automations.Add(new AutomationSettings { Name = "a", At = "03:00" }));
        Finds("not a day", s => s.Automations.Add(new AutomationSettings { Name = "a", Task = "t", At = "03:00", Days = ["Someday"] }));
        Finds("llm.apiKey", s => s.Llm.Provider = "claude");
        Finds(".cmd file", s => s.Llm.CliPath = "C:\\npm\\claude.cmd");
    }

    [Test]
    public void A_server_uses_the_LLM_of_its_hub_unless_it_has_a_choice_of_its_own()
    {
        static string Used(string provider, bool hasHub, string model = "") => new Settings { Llm = { Provider = provider, Model = model }, Fleet = { Hub = hasHub ? new string('a', 64) : "" } }.LlmProvider;

        Assert.That(new[] { Used("", true), Used("", false), Used("hub", true), Used("hub", false), Used("none", true), Used("claude", true), Used("", true, "qwen3:8b") },
            Is.EqualTo(new[] { "hub", "none", "hub", "none", "none", "claude", "openai" }));
    }
}
