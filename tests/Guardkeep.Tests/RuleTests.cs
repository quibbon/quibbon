using Guardkeep.Metrics;
using Guardkeep.Platform;
using Guardkeep.Rules;

namespace Guardkeep.Tests;

public class RuleTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);

    private static Snapshot At(double minute, double memory = 10, ServiceState nginx = ServiceState.Running, bool up = true, int latency = 10) =>
        new(Start.AddMinutes(minute), new MachineMetrics(0, 100, (long)(100 - memory), [], 0, 0), [new ServiceStatus("nginx", nginx)], [new WebsiteStatus("shop", "http://x", up, up ? 200 : null, latency, null)]);

    private static RuleEngine Engine() => new(new MonitorSettings { Services = ["nginx"], Websites = [new WebsiteSettings { Name = "shop", Url = "http://x", SlowMs = 1000 }] });

    [Test]
    public void A_condition_must_hold_and_is_reported_once()
    {
        var rules = Engine();

        Assert.That(rules.Evaluate(At(0, memory: 95)).Opened, Is.Empty);
        Assert.That(rules.Evaluate(At(5, memory: 50)).Opened, Is.Empty, "it starts over");
        Assert.That(rules.Evaluate(At(6, memory: 95)).Opened, Is.Empty);
        Assert.That(rules.Evaluate(At(15.9, memory: 95)).Opened, Is.Empty);
        Assert.That(rules.Evaluate(At(16, memory: 95)).Opened.Select(p => p.Key), Is.EqualTo(new[] { "memory" }));
        Assert.That(rules.Evaluate(At(17, memory: 95)).Opened, Is.Empty);
        Assert.That(rules.Evaluate(At(18)).ClosedKeys, Is.EqualTo(new[] { "memory" }));
    }

    [Test]
    public void A_container_that_only_runs_for_a_moment_is_still_broken()
    {
        var rules = new RuleEngine(new MonitorSettings { Services = ["docker:shop"] });
        RuleChanges Look(double minute, params ServiceStatus[] services) => rules.Evaluate(new Snapshot(Start.AddMinutes(minute), new MachineMetrics(0, 100, 90, [], 0, 0), services, []));
        ServiceStatus stopped = new("docker:shop", ServiceState.Stopped), running = new("docker:shop", ServiceState.Running);

        Look(0, stopped);
        Assert.That(Look(1, stopped).Opened, Has.Count.EqualTo(1));
        Assert.That(Look(2, running).ClosedKeys, Is.Empty);
        var again = Look(2.5, stopped);
        Assert.That((again.Opened.Count, again.ClosedKeys.Count), Is.EqualTo((0, 0)));
        Assert.That(Look(3, running).ClosedKeys, Is.Empty, "the time starts over");
        Assert.That(Look(3.5, running).ClosedKeys, Is.EqualTo(new[] { "service:docker:shop" }));

        Look(4, stopped);
        Look(5, stopped);
        Assert.That(Look(5.1).ClosedKeys, Has.Count.EqualTo(1), "nobody watches it any more");
    }

    [Test]
    public void A_disk_can_have_limits_of_its_own()
    {
        const long Gb = 1L << 30;
        var (root, usb, big, efi) = OperatingSystem.IsWindows() ? (@"C:\", @"D:\", @"E:\", @"F:\") : ("/", "/media/usb", "/big", "/boot/efi");
        var rules = new RuleEngine(new MonitorSettings
        {
            Disks =
            [
                new DiskSettings { Path = usb.TrimEnd('\\'), Percent = 60, Minutes = 5, Required = true },
                new DiskSettings { Path = big, FreeGb = 50 },
                new DiskSettings { Path = efi, Enabled = false },
            ],
        });
        string[] Opened(double minute, params DiskUsage[] disks) =>
            rules.Evaluate(new Snapshot(Start.AddMinutes(minute), new MachineMetrics(0, 100, 90, disks, 0, 0), [], [])).Opened.Select(p => p.Key).ToArray();

        Assert.That(Opened(0, new(root, 100 * Gb, 15 * Gb), new(usb, 100 * Gb, 30 * Gb), new(big, 1000 * Gb, 60 * Gb), new(efi, Gb, 0)), Is.Empty, "85%, over 60% but not for long, 94% with enough free, not watched");
        Assert.That(Opened(5, new(root, 100 * Gb, 5 * Gb), new(usb, 100 * Gb, 30 * Gb), new(big, 1000 * Gb, 40 * Gb), new(efi, Gb, 0)), Is.EquivalentTo(new[] { $"disk:{root}", $"disk:{usb}", $"disk:{big}" }));
        Assert.That(Opened(6), Is.Empty);
        Assert.That(Opened(7), Is.EqualTo(new[] { $"disk-missing:{usb.TrimEnd('\\')}" }));
    }

    [Test]
    public void An_unreadable_service_neither_opens_nor_closes()
    {
        var rules = Engine();

        Assert.That(rules.Evaluate(At(0, nginx: ServiceState.Unknown)).Opened, Is.Empty);
        Assert.That(rules.Evaluate(At(1, nginx: ServiceState.Stopped)).Opened, Has.Count.EqualTo(1));
        Assert.That(rules.Evaluate(At(2, nginx: ServiceState.Unknown)).ClosedKeys, Is.Empty);
        Assert.That(rules.Evaluate(At(3)).ClosedKeys, Is.EqualTo(new[] { "service:nginx" }));
    }

    [Test]
    public void Websites_can_be_down_or_slow()
    {
        var rules = Engine();
        rules.Evaluate(At(0, up: false));
        Assert.That(rules.Evaluate(At(1, up: false)).Opened.Single().Key, Is.EqualTo("website-down:shop"));

        rules.Evaluate(At(2, latency: 2000));
        Assert.That(rules.Evaluate(At(7, latency: 2000)).Opened.Single().Key, Is.EqualTo("website-slow:shop"));
    }

    [Test]
    public void Restored_problems_are_not_reported_again()
    {
        var rules = Engine();
        rules.Restore(["service:nginx"]);

        Assert.That(rules.Evaluate(At(0, nginx: ServiceState.Stopped)).Opened, Is.Empty);
    }

    [Test]
    public void Linux_sources_are_parsed()
    {
        Assert.That(MetricsReader.ParseProcStat("cpu  10 0 10 70 10 0 0 0 5 0"), Is.EqualTo((80UL, 100UL)));
        Assert.That(MetricsReader.ParseMemInfo(["MemTotal:  1000 kB", "MemFree: 1 kB", "MemAvailable:   400 kB"]), Is.EqualTo((1024000L, 409600L)));
        Assert.That(MetricsReader.ParseMountInfo(["36 35 98:0 / /var rw,noatime master:1 - ext3 /dev/root rw", "40 35 8:33 / /media/my\\040disk rw - fuseblk /dev/sdc1 rw", "41 35 0:50 / /net rw - nfs4 nas:/x rw"]),
            Is.EqualTo(new Dictionary<string, (string, bool)> { ["/var"] = ("98:0", true), ["/media/my disk"] = ("8:33", true), ["/net"] = ("0:50", false) }));
        Assert.That(SystemdServiceManager.Parse("LoadState=loaded\nActiveState=failed"), Is.EqualTo(ServiceState.Stopped));
        Assert.That(SystemdServiceManager.Parse("LoadState=not-found\nActiveState=inactive"), Is.EqualTo(ServiceState.NotFound));
    }
}
