using Guardkeep.History;
using Guardkeep.Metrics;
using Guardkeep.Probes;
using Guardkeep.Rules;

namespace Guardkeep.Tests;

public class TrendsTests
{
    private const long Gb = 1L << 30;
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static Snapshot At(double hour, double usedGb = 50, double cpu = 10, bool up = true, double totalGb = 100) =>
        new(Start.AddHours(hour), new MachineMetrics(cpu, 100, 60, [new DiskUsage("/", (long)(totalGb * Gb), (long)((totalGb - usedGb) * Gb))], 1000, 2000), [], [new WebsiteStatus("shop", "http://x", up, 200, up ? 100 : 15000, null)]);

    private static IReadOnlyList<DiskForecast> Forecasts(int hours, Func<int, double> usedGb)
    {
        var trends = new Trends(null, 30);
        for (var hour = 0; hour < hours; hour++) trends.Add(At(hour, usedGb(hour)));
        return trends.Forecasts;
    }

    [Test]
    public void An_hour_has_averages_and_old_ones_go_away()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "trends.json");
        var trends = new Trends(path, 7);
        trends.Add(At(0));
        trends.Add(At(8 * 24, usedGb: 40, cpu: 10));
        trends.Add(At(8 * 24 + .5, usedGb: 41, cpu: 30, up: false));

        var hour = new Trends(path, 7).Hours.Single();
        Assert.That((hour.At, hour.Rounds, hour.Cpu, hour.HighestCpu, hour.Memory, hour.NetworkOut), Is.EqualTo((Start.AddDays(8), 2, 20.0, 30.0, 40.0, 2000.0)));
        Assert.That(hour.Disks["/"], Is.EqualTo(new DiskHour(41 * Gb, 100 * Gb)));
        Assert.That(hour.Websites["shop"], Is.EqualTo(new SiteHour(2, 1, 100)), "a failure has no answer time");
    }

    [Test]
    public void A_file_that_is_broken_and_a_clock_that_was_wrong_do_no_harm()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "trends.json");
        File.WriteAllText(path, "[{");
        var trends = new Trends(path, 30);
        trends.Add(At(24 * 365));
        trends.Add(At(5));

        Assert.That(trends.Hours.Select(h => h.At), Is.EqualTo(new[] { Start.AddHours(5) }));
    }

    [Test]
    public void Steady_growth_tells_when_the_disk_is_full()
    {
        var forecast = Forecasts(150, hour => 40 + hour / 24.0 * 5).Single();

        Assert.That(forecast.Days, Is.EqualTo((60 - 149 / 24.0 * 5) / 5).Within(.1));
        Assert.That(forecast.BytesPerDay, Is.EqualTo(5 * Gb).Within(Gb / 100));
        Assert.That(forecast.Describe(), Is.EqualTo("full in about 6 days, because it grows by about 5.0 GB a day"));
        Assert.That(Forecasts(150, hour => 40 + hour / 24 * 5).Single().Days, Is.InRange(5, 7), "a backup each night");
    }

    [Test]
    public void No_forecast_without_steady_growth()
    {
        Assert.That(Forecasts(100, hour => 40 + hour / 10.0), Is.Empty, "too short");
        Assert.That(Forecasts(168, hour => hour < 100 ? 20 : 80), Is.Empty, "one large file");
        for (var hoursAgo = 1; hoursAgo < 160; hoursAgo += 7) Assert.That(Forecasts(168, hour => hour < 168 - hoursAgo ? 20 : 80), Is.Empty, $"one large file, {hoursAgo} hours ago");
        Assert.That(Forecasts(168, hour => 40 + hour % 24), Is.Empty, "filled and cleaned each day");
        Assert.That(Forecasts(168, hour => Math.Min(90, 20 + hour)), Is.Empty, "the copy has ended");
        Assert.That(Forecasts(168, hour => 40 + hour / 1000.0), Is.Empty, "years away");
        Assert.That(Forecasts(168, hour => 90 - hour / 10.0), Is.Empty, "it shrinks");
    }

    [Test]
    public void A_larger_disk_begins_anew()
    {
        var trends = new Trends(null, 30);
        for (var hour = 0; hour < 130; hour++) trends.Add(At(hour, 40 + hour / 5.0));
        Assert.That(trends.Forecasts, Has.Count.EqualTo(1));
        for (var hour = 130; hour < 150; hour++) trends.Add(At(hour, 40 + hour / 5.0, totalGb: 500));
        Assert.That(trends.Forecasts, Is.Empty);
    }

    [Test]
    public void A_disk_that_is_full_soon_is_a_problem_before_it_is_full()
    {
        var rules = new RuleEngine(new MonitorSettings());
        RuleChanges See(double hour, double days, double used = 70) => rules.Evaluate(At(hour, used) with { Forecasts = [new DiskForecast("/", days, 4 * Gb)] });

        Assert.That(See(0, 7.4).Opened, Is.Empty);
        Assert.That(See(1, 6.6).Opened, Is.Empty, "not for an hour yet");
        var problem = See(2, 6.4).Opened.Single();
        Assert.That((problem.Key, problem.Title), Is.EqualTo(("disk-soon:/", "Disk / will be full in about 6 days")));
        Assert.That(problem.Details, Is.EqualTo("Disk / is 70% full with 30.0 GB free, and will be full in about 6 days, because it grows by about 4.0 GB a day."));
        Assert.That(See(3, 8).ClosedKeys, Is.Empty, "a little better is not solved");
        Assert.That(See(4, 11).ClosedKeys, Is.EqualTo(new[] { "disk-soon:/" }));
        See(5, 3);
        See(6, 3);
        var full = See(7, 1, used: 95);
        Assert.That((full.Opened.Single().Key, full.ClosedKeys.Single()), Is.EqualTo(("disk:/", "disk-soon:/")), "one problem at a time");
    }

    [Test]
    public void The_warning_can_be_switched_off()
    {
        var rules = new RuleEngine(new MonitorSettings { History = new HistorySettings { DiskFullDays = 0 } });
        for (var hour = 0; hour < 3; hour++) Assert.That(rules.Evaluate(At(hour) with { Forecasts = [new DiskForecast("/", 1, Gb)] }).Opened, Is.Empty);
    }

    [Test]
    public async Task The_AI_can_look_at_the_last_weeks()
    {
        var trends = new Trends(null, 30);
        Assert.That(new HistoryProbe(trends).IsOffered, Is.False);
        for (var hour = 0; hour < 144; hour++) trends.Add(At(hour, 40 + hour / 6.0, cpu: hour == 30 ? 90 : 10, up: hour != 30));

        var probe = new HistoryProbe(trends);
        var text = await probe.RunAsync(Arguments.Check([], new Dictionary<string, string>()), default);
        Assert.That(probe.IsOffered, Is.True);
        Assert.That(text, Does.Contain("2026-12-02: CPU 13% (highest 90%), memory 40%, disk / 47.8 GB of 100.0 GB, shop up 95.8% 100 ms\n").And.Contain("23:00: CPU 10%").And.Contain("Disk /: full in about 9 days"));
        Assert.That(text.Split('\n'), Has.Length.LessThan(23));
    }
}
