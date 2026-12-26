using Guardkeep.Fleet;
using Guardkeep.History;
using Guardkeep.Incidents;
using Guardkeep.Metrics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Guardkeep.Tests;

public class WeeklyTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();


    private Incident Problem(string id, string key, string title, double daysAgo, IncidentState state = IncidentState.Resolved, params Proposal[] proposals) =>
        new(id, key, title, _clock.Now.AddDays(-daysAgo), "x") { State = state, Proposals = [.. proposals] };

    private static Proposal Done(string preview) => new("p", "restart_service", new Dictionary<string, string>(), "", preview, "", ProposalState.Succeeded);

    private string[] Lines(IReadOnlyList<Incident> incidents, IReadOnlyList<ServerEvent>? events = null, Trends? trends = null, bool isDryRun = false) =>
        Week.Of(incidents, key => key == "watch:reboot", isDryRun, events ?? [], trends, "", _clock.Now).Select(l => l.Text).ToArray();

    [Test]
    public void A_week_tells_what_a_person_wants_to_know()
    {
        Incident[] incidents =
        [
            Problem("1", "website-down:shop", "Website shop is down", 1, IncidentState.Resolved, Done("Restart nginx.\nMore of it.")),
            Problem("2", "website-down:shop", "Website shop is down", 2),
            Problem("3", "disk:/", "Disk / is almost full", 3, IncidentState.NeedsYou),
            Problem("4", "watch:reboot", "The server needs a reboot", 3, IncidentState.NeedsYou),
            Problem("5", "attack:1.2.3.4", "Attack from 1.2.3.4", 1),
            Problem("6", "cpu", "CPU usage is high", 9),
            new("7", null, "A question", _clock.Now.AddDays(-1), "x") { State = IncidentState.Answered },
        ];
        ServerEvent[] events =
        [
            new(_clock.Now.AddDays(-1), EventKind.Update, "12 packages") { Items = [.. Enumerable.Range(0, 12).Select(i => $"p{i}")] },
            new(_clock.Now.AddDays(-20), EventKind.Update, "Package old"),
            new(_clock.Now.AddDays(-2), EventKind.Start, "The server started"),
        ];

        Assert.That(Lines(incidents, events), Is.EqualTo(new[]
        {
            "Needs you: Disk / is almost full",
            "4 problems, 2 solved: Website shop is down (2 times); Disk / is almost full; The server needs a reboot",
            "1 action by Guardkeep: Restart nginx",
            "1 attack noticed",
            "12 packages updated or installed",
            "Restarted once",
        }));
        Assert.That(Lines(incidents, isDryRun: true), Has.None.Contains("by Guardkeep"), "nothing was really done");
        Assert.That(Lines([]), Is.Empty);
    }

    [Test]
    public void A_week_knows_websites_and_disks()
    {
        var trends = new Trends(null, 30);
        for (var hour = 150; hour > 0; hour--)
            trends.Add(new Snapshot(_clock.Now.AddHours(-hour), new MachineMetrics(1, 100, 50, [new DiskUsage("/", 100L << 30, (long)((10 + hour / 24.0 * 5) * (1L << 30)))], 0, 0), [],
                [new WebsiteStatus("shop", "http://x", hour != 5, 200, 10, null), new WebsiteStatus("blog", "http://y", true, 200, 10, null)]));

        Assert.That(Lines([], trends: trends), Is.EqualTo(new[] { "Disk /: full in about 2 days, because it grows by about 5.0 GB a day", "shop was up 99.33% of the time" }));
    }

    [Test]
    public void The_message_begins_with_what_needs_a_person_and_is_never_too_long()
    {
        var now = new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero);
        var fine = new ServerWeek("mail", [new WeekLine(WeekKind.Change, "Restarted once")]);
        var text = Weekly.Write([fine, new ServerWeek("old", [], "It is not connected."), new ServerWeek("shop", [new WeekLine(WeekKind.NeedsYou, "Needs you: A"), new WeekLine(WeekKind.Problem, "1 problem, not solved: A")])], now);

        Assert.That(text, Is.EqualTo("🟠 The week from 21 December to 28 December\n\nNothing went wrong on mail.\n\nshop\n• Needs you: A\n• 1 problem, not solved: A\n\nold\n• It is not connected."));
        Assert.That(Weekly.Write([fine, fine with { Name = "shop" }], now), Is.EqualTo("🟢 The week from 21 December to 28 December\n\nAll servers were fine."));
        var many = Weekly.Write([.. Enumerable.Range(0, 100).Select(i => new ServerWeek($"server{i}", [new WeekLine(WeekKind.Problem, new string('x', 200))]))], now);
        Assert.That(many, Has.Length.LessThan(3400).And.EndsWith("more."));
    }

    private Weekly New(bool isOn = true) => new(null!, null, isOn, Path.Combine(_folder.Path, "weekly.json"), [], _clock, NullLogger<Weekly>.Instance);

    [Test]
    public void It_is_sent_once_a_week_also_after_a_restart()
    {
        using var first = New();
        Assert.That((first.Plan, first.TakeDue()), Is.EqualTo((new WeeklyPlan(true, DayOfWeek.Monday, "08:00"), false)), "nothing to tell on the first day");

        var sent = new List<DateTimeOffset>();
        for (var hour = 0; hour < 21 * 24; hour++)
        {
            _clock.Now += TimeSpan.FromHours(1);
            using var again = New();
            if (again.TakeDue()) sent.Add(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone));
        }

        Assert.That(sent, Has.Count.EqualTo(3));
        Assert.That(sent.Select(s => (s.DayOfWeek, s.Hour)).Distinct(), Is.EqualTo(new[] { (DayOfWeek.Monday, sent[0].Hour) }));
        Assert.That(sent[0].Hour, Is.InRange(8, 9));
    }

    [Test]
    public void A_choice_is_kept_and_a_time_long_ago_is_not_made_up_for()
    {
        using (var weekly = New(isOn: false))
        {
            Assert.That(weekly.Plan.IsOn, Is.False);
            Assert.That(() => weekly.Change(new WeeklyPlan(true, DayOfWeek.Friday, "25:00")), Throws.TypeOf<RejectedException>());
            weekly.Change(new WeeklyPlan(true, _clock.GetUtcNow().AddDays(2).DayOfWeek, "00:00"));
        }

        _clock.Now += TimeSpan.FromDays(4);
        using var later = New(isOn: false);
        Assert.That((later.Plan.IsOn, later.TakeDue()), Is.EqualTo((true, false)));
    }
}
