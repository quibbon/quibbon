using Microsoft.Extensions.Configuration;
using Quibbon.Platform;
using Quibbon.Setup;

namespace Quibbon.Tests;

public class SetupTests
{
    private static ScanResult Scan() => new(["ssh", "docker:proxy", "docker:shop"], "docker:proxy", ["shop.example.com"], [], [new NamedPath { Name = "proxy", Path = "docker:proxy" }],
        [new NamedPath { Name = "data", Path = Path.GetTempPath() }], [], Docker: true, Firewall: true, "203.0.113.9", [], []);

    [Test]
    public void The_written_settings_are_valid_and_change_nothing()
    {
        using var folder = new TempFolder();
        var path = folder.File("quibbon.json", SetupCommand.Write(Scan(), new LlmChoice("openai", ServerScan.OllamaUrl + "/v1", "qwen3:4b", "secret")));
        var settings = new ConfigurationBuilder().AddJsonFile(path).Build().Get<Settings>(o => o.ErrorOnUnknownConfiguration = true)!;

        Assert.That(SettingsCheck.Problems(settings), Is.Empty);
        Assert.That(settings.Harness.DryRun, Is.True);
        Assert.That(settings.Harness.Firewall.NeverBlock, Is.EqualTo(new[] { "203.0.113.9" }));
        Assert.That((settings.Monitor.Websites.Single().Log, settings.Monitor.Websites.Single().Service), Is.EqualTo(("proxy", "docker:proxy")));
        Assert.That(settings.Llm.TimeoutSeconds, Is.EqualTo(900));
        Assert.That(File.ReadAllText(path), Does.Not.Contain("secret"));
    }

    [Test]
    public async Task Settings_that_exist_are_kept()
    {
        using var folder = new TempFolder();
        var path = folder.File("quibbon.json", "mine");

        Assert.That(await SetupCommand.RunAsync(path, ask: false, default), Is.EqualTo(1));
        Assert.That(File.ReadAllText(path), Is.EqualTo("mine"));
    }

    [Test]
    public void Known_services_and_those_somebody_added_are_chosen()
    {
        const string Show = """
            Id=ssh.service
            FragmentPath=/usr/lib/systemd/system/ssh.service

            Id=systemd-logind.service
            FragmentPath=/usr/lib/systemd/system/systemd-logind.service
            Description=User Login Management

            Id=postgresql@16-main.service
            FragmentPath=/usr/lib/systemd/system/postgresql@.service

            Id=shop-worker.service
            FragmentPath=/etc/systemd/system/shop-worker.service

            Id=quibbon.service
            FragmentPath=/etc/systemd/system/quibbon.service

            Id=php8.3-fpm.service
            FragmentPath=/usr/lib/systemd/system/php8.3-fpm.service
            """;

        var (chosen, others) = ServerScan.ChooseServices(Show);
        Assert.That(chosen, Is.EqualTo(new[] { "php8.3-fpm", "postgresql@16-main", "shop-worker", "ssh" }));
        Assert.That(others, Is.EqualTo(new[] { new RunningService("systemd-logind", "User Login Management") }));
    }
}
