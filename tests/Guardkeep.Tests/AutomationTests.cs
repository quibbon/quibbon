using Guardkeep.Attacks;
using Guardkeep.Fleet;
using Guardkeep.Incidents;
using Guardkeep.Probes;

namespace Guardkeep.Tests;

public class AutomationTests
{
    private readonly FakeClock _clock = new();

    private AutomationSchedule Schedule(AutomationSettings automation, DateTimeOffset? last = null) => new([automation], _ => last, _clock);

    [SetUp]
    public void SetUp() => (_clock.Now, _clock.Zone) = (new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc); // a Wednesday

    [Test]
    public void A_time_of_day_is_local_and_can_be_limited_to_days()
    {
        _clock.Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");

        Assert.That(Schedule(new() { Name = "a", At = "03:00" }).NextRun("a"), Is.EqualTo(new DateTimeOffset(2026, 12, 24, 1, 0, 0, TimeSpan.Zero)));
        Assert.That(Schedule(new() { Name = "a", At = "11:00" }).NextRun("a"), Is.EqualTo(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero)));
        Assert.That(Schedule(new() { Name = "a", At = "03:00", Days = ["sunday"] }).NextRun("a"), Is.EqualTo(new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero)));
        Assert.That(Schedule(new() { Name = "a", At = "03:00", Days = ["Wednesday"] }).NextRun("a"), Is.EqualTo(new DateTimeOffset(2026, 12, 30, 1, 0, 0, TimeSpan.Zero)));
    }

    [Test]
    public void The_hour_that_daylight_saving_skips_runs_an_hour_later()
    {
        _clock.Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome");
        _clock.Now = new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero);

        Assert.That(Schedule(new() { Name = "a", At = "02:30" }).NextRun("a"), Is.EqualTo(new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero)));
    }

    [Test]
    public void A_due_automation_is_taken_once_and_an_interval_survives_a_restart()
    {
        var every = new AutomationSettings { Name = "a", EveryMinutes = 60 };
        Assert.That(Schedule(every, last: _clock.Now.AddMinutes(-50)).NextRun("a"), Is.EqualTo(_clock.Now.AddMinutes(10)));

        var schedule = Schedule(every);
        Assert.That(schedule.TakeDue(), Is.Empty);
        _clock.Now += TimeSpan.FromHours(5);
        Assert.That(schedule.TakeDue(), Has.Count.EqualTo(1));
        Assert.That(schedule.TakeDue(), Is.Empty);
    }

    [Test]
    public void Ssh_logins_are_counted_by_the_real_address()
    {
        var text = Count(
        [
            "Failed password for root from 203.0.113.9 port 4242 ssh2",
            "Connection closed by authenticating user root 203.0.113.9 port 4242 [preauth]",
            "Connection closed by invalid user x from 8.8.8.8 port 1 203.0.113.9 port 4243 [preauth]",
            "Failed password for invalid user a from 8.8.8.8 port 22 ssh2 from 198.51.100.1 port 5 ssh2",
            "Accepted publickey for ale from 192.0.2.7 port 50000 ssh2: ED25519 SHA256:abc",
            "Server listening on 0.0.0.0 port 22.",
        ]);

        Assert.That(text, Does.Contain("Failed SSH logins: 3\n").And.Contain("203.0.113.9: 2").And.Contain("198.51.100.1: 1").And.Contain("ale from 192.0.2.7 (publickey): 1"));
        Assert.That(text, Does.Not.Contain("8.8.8.8"));
        var password = Count(["Accepted password for ale from 192.0.2.7 port 50001 ssh2"]);
        Assert.That(Redactor.Redact(password), Is.EqualTo(password), "the count must reach the LLM");
        Assert.That(FailedLoginsProbe.CountWindows(SshLog.ReadWindows(Event("203.0.113.9") + Event("-"))), Does.Contain("203.0.113.9: 1").And.Contain("unknown: 1"));

        static string Count(string[] lines) => FailedLoginsProbe.CountSsh(SshLog.Read(lines.Select(l => (DateTimeOffset.UnixEpoch, l))));
        static string Event(string address) => $"<Event><System><TimeCreated SystemTime='2026-12-23T08:00:00.1234567Z'/></System><Data Name='IpAddress'>{address}</Data></Event>";
    }

    [Test]
    public void Those_of_the_dashboard_are_kept_and_never_act_alone()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "automations.json");
        AutomationSchedule Open() => new([new AutomationSettings { Name = "fixed", EveryMinutes = 60, Task = "x" }], _ => null, _clock, file);
        var schedule = Open();
        schedule.Save(new AutomationSettings { Name = "mine", EveryMinutes = 60, Task = "x", MayAct = true }, "");
        Assert.That(() => schedule.Save(new AutomationSettings { Name = "Fixed", EveryMinutes = 60, Task = "x" }, ""), Throws.TypeOf<RejectedException>());
        Assert.That(() => schedule.Save(new AutomationSettings { Name = "other", EveryMinutes = 60, Task = "x" }, "fixed"), Throws.TypeOf<RejectedException>());
        Assert.That(schedule.Delete("fixed"), Is.False);
        Assert.That(schedule.Pause("mine", true) && schedule.Pause("fixed", true), Is.True);
        schedule.Save(new AutomationSettings { Name = "renamed", EveryMinutes = 60, Task = "y" }, "mine");

        File.WriteAllText(file, File.ReadAllText(file).Replace("\"mayAct\": false", "\"mayAct\": true"));
        schedule = Open();
        Assert.That(schedule.Find("renamed")!.MayAct, Is.False);
        Assert.That(schedule.Find("mine"), Is.Null);
        _clock.Now = _clock.Now.AddHours(2);
        Assert.That(schedule.TakeDue(), Is.Empty);
        schedule.Pause("renamed", false);
        Assert.That(schedule.NextRun("renamed"), Is.EqualTo(_clock.Now.AddMinutes(60)));

        File.WriteAllText(file, "{");
        Assert.That(Open().All.Select(a => a.Name), Is.EqualTo(new[] { "fixed" }));
        Assert.That(File.Exists(file + ".unreadable"));
    }

    [Test]
    public void Attacks_are_collected_until_somebody_wants_each_of_them()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "alerts.json");
        File.WriteAllText(file, """{"Topics":[],"Problems":{}}"""); // As an older version wrote it.
        var switches = new AlertSwitches(file);
        Assert.That(new[] { "attack:1.2.3.4", "attack:login:1.2.3.4", "cpu", null }.Select(k => (switches.IsCollected(k), switches.IsSilent(k))), Is.EqualTo(new[] { (true, true), (false, false), (false, false), (false, false) }));
        switches.SwitchTopic(AlertSwitches.AtOnce, true);
        switches = new AlertSwitches(file);
        Assert.That((switches.IsCollected("attack:1.2.3.4"), switches.IsSilent("attack:1.2.3.4")), Is.EqualTo((false, false)));
        switches.SwitchTopic(AlertSwitches.AtOnce, false);
        switches.SwitchTopic("attacks", false);
        Assert.That((switches.IsCollected("attack:1.2.3.4"), switches.IsSilent("attack:1.2.3.4")), Is.EqualTo((false, true)));
    }

    [Test]
    public void The_daily_summary_counts_the_attacks_of_a_day()
    {
        var now = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        Incident Attack(string address, string what, double hoursAgo, IncidentState state, params ProposalState[] proposals) => new(address, $"attack:{address}", $"Possible attack from {address}: {what}", now.AddHours(-hoursAgo), "x")
            { State = state, Proposals = [.. proposals.Select(p => new Proposal("p", "block_address", new Dictionary<string, string>(), "", "", "") { State = p })] };
        Incident[] incidents =
        [
            Attack("1.1.1.1", "password guessing", 1, IncidentState.Resolved, ProposalState.Succeeded), Attack("1.1.1.2", "scanning the website for weak spots", 2, IncidentState.NeedsYou),
            Attack("1.1.1.3", "password guessing", 30, IncidentState.NeedsYou), new("c", "cpu", "CPU", now, "x"),
        ];
        var day = AttackDay.Of(incidents, new AlertSwitches(null), now);
        Assert.That(day, Is.EqualTo(new AttackDay(true, 2, 1, 1, 1)));
        Assert.That(AttackDigest.Write([("web1", day)]), Does.Contain("web1: 2 attackers. 1 guessed passwords, 1 searched or flooded the website. 1 was blocked, 1 still open"));
        Assert.That(AttackDigest.Write([]), Is.Null);
    }

    [Test]
    public void A_silent_problem_sends_nothing_but_a_break_in_always_does()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "alerts.json");
        var switches = new AlertSwitches(file);
        Assert.That(switches.SwitchTopic("attacks", false) && switches.SwitchTopic("load", false) && switches.SwitchProblem("watch:failed:thermald.service", "thermald failed", false));
        Assert.That(switches.SwitchProblem("attack:login:1.2.3.4", "x", false), Is.False);
        switches = new AlertSwitches(file);
        Assert.That(new[] { "cpu", "attack:1.2.3.4", "watch:failed:thermald.service", "watch:failed:other.service", "attack:login:1.2.3.4", "disk:/", null }.Select(switches.IsSilent), Is.EqualTo(new[] { true, true, true, false, false, false, false }));
        switches.SwitchProblem("watch:failed:thermald.service", "", true);
        Assert.That(switches.IsSilent("watch:failed:thermald.service"), Is.False);
    }
}
