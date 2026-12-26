using System.Net;
using Guardkeep.Actions;
using Guardkeep.Fleet;
using Guardkeep.Incidents;
using Guardkeep.Llm;
using Guardkeep.Probes;
using Guardkeep.Rules;
using Guardkeep.Telegram;
using Guardkeep.Updates;
using Microsoft.Extensions.Logging.Abstractions;

namespace Guardkeep.Tests;

/// <summary>The nightly security review and the weekly cleanup, and the warning about updates.</summary>
public class RoutineTests
{
    private const string AllFine = """{"step":"diagnosis","check":"none","summary":"Nothing unusual.","cause":"","severity":"low","actions":[]}""";
    private const string Logins = "Failed SSH logins: 312\n203.0.113.5: 300\n198.51.100.7: 12\n\nSuccessful SSH logins: 1\nale from 192.0.2.10 (publickey): 1\n";
    private const string Overview = "Time: now\nCPU: 3%\nDisk /: 61% used, 30 GB of 80 GB free\n";

    private static readonly AutomationSettings Nightly = new() { Name = "Nightly", Kind = Routine.Security, At = "03:00" };
    private static readonly AutomationSettings Weekly = new() { Name = "Weekly", Kind = Routine.Cleanup, At = "04:00" };

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private Settings _settings = null!;
    private IncidentStore _store = null!;
    private TelegramNotifier _telegram = null!;

    [SetUp]
    public void SetUp()
    {
        (_folder, _clock.Now) = (new TempFolder(), new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        _store = new IncidentStore(Path.Combine(_folder.Path, "incidents.json"));
        _telegram = new TelegramNotifier();
        var temp = Directory.CreateDirectory(Path.Combine(_folder.Path, "temp")).FullName;
        _settings = new Settings
        {
            Diagnostics = { Directories = [new NamedPath { Name = "temp", Path = temp }] },
            Harness = { DryRun = false, Cleanup = [new CleanupTarget { Name = "temp", Path = temp, Pattern = "*.tmp", OlderThanDays = 7 }, new CleanupTarget { Name = "empty", Path = temp, Pattern = "*.old", OlderThanDays = 7 }] },
        };
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private IncidentDesk Desk(ILanguageModel model)
    {
        var harness = new Harness([new CleanDiskAction(_settings.Harness, _clock)], _settings.Harness, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock);
        return new IncidentDesk(_store, new ProbeCatalog([new FakeProbe("failed_logins", Logins), new DirectorySizeProbe(_settings)]), new FirstChecks(_settings), harness, model, _settings.Llm, [_telegram], _clock);
    }

    private List<TelegramNotifier.Outgoing> Sent()
    {
        var all = new List<TelegramNotifier.Outgoing>();
        while (_telegram.Messages.TryRead(out var message)) all.Add(message);
        return all;
    }

    [Test]
    public async Task The_LLM_gets_the_facts_at_once_and_a_quiet_report_follows()
    {
        var model = new ScriptedModel(AllFine);
        var desk = Desk(model);
        var run = desk.Run(Nightly, Overview, "misses security fixes")!;
        await desk.InvestigateAsync(run.Id, default);

        Assert.That(model.Requests.Single().Prompt, Does.Contain("Review the security").And.Contain("203.0.113.5: 300").And.Contain("Problems found in the last 24 hours: 0").And.Contain("misses security fixes"));
        var message = Sent().Single();
        Assert.That(message.IsQuiet, Is.True);
        Assert.That(message.Html, Does.StartWith("🟢 <b>Nightly</b>\nReport\n").And.Contain("Nothing unusual."));
    }

    [Test]
    public async Task Without_an_LLM_the_report_has_the_numbers()
    {
        var desk = Desk(new NoModel());
        _store.Add(new Incident("1", "disk:/", "Disk / is almost full", _clock.Now.AddHours(-2), "b"));
        var run = desk.Run(Nightly, Overview)!;
        await desk.InvestigateAsync(run.Id, default);

        Assert.That(_store.Find(run.Id)!.IsQuiet, Is.True);
        var text = Sent().Single().Html;
        Assert.That(text, Does.Contain("Failed SSH logins: 312\nSuccessful SSH logins: 1\nale from 192.0.2.10 (publickey): 1").And.Contain("Problems found in the last 24 hours: 1. Still open: 1.\nOpen: Disk / is almost full")
            .And.Contain("no LLM looked at them").And.Not.Contain("203.0.113.5").And.Not.Contain("CPU"));
    }

    [Test]
    public async Task Without_an_LLM_the_cleanup_still_proposes_what_the_settings_know()
    {
        _folder.File("temp/a.tmp", new string('x', 5000), ageDays: 30);
        _folder.File("temp/new.tmp", ageDays: 1);
        var desk = Desk(new NoModel());
        var run = desk.Run(Weekly, Overview)!;
        await desk.InvestigateAsync(run.Id, default);

        var done = _store.Find(run.Id)!;
        Assert.That(done.State, Is.EqualTo(IncidentState.WaitingForApproval));
        Assert.That(done.Proposals.Single().Arguments["target"], Is.EqualTo("temp"), "the other target has nothing to delete");
        var message = Sent().Single();
        Assert.That(message.Html, Does.Contain("Disk /: 61% used").And.Contain("Can be cleaned: temp, 1 files").And.Contain("Permanently delete files"));
        Assert.That((message.IsQuiet, message.Buttons.Count), Is.EqualTo((false, 2)));
        Assert.That(File.Exists(Path.Combine(_folder.Path, "temp", "a.tmp")), Is.True, "nothing happens before the approval");

        await desk.ApproveAsync(run.Id, done.Proposals[0].Id, "me", default);
        Assert.That(Directory.GetFiles(Path.Combine(_folder.Path, "temp")).Select(Path.GetFileName), Is.EqualTo(new[] { "new.tmp" }));
    }

    [Test]
    public async Task When_the_LLM_of_the_hub_is_away_the_report_comes_without_it_and_the_rest_waits()
    {
        var desk = Desk(new HubModel(manage: false, _clock));
        using var stop = new CancellationTokenSource();
        var working = desk.RunAsync(stop.Token);
        var question = desk.Ask("Why?");
        var run = desk.Run(Nightly, Overview)!;
        var rules = new RuleEngine(new MonitorSettings());
        desk.Apply(new RuleChanges([], []), rules);
        await Task.Delay(100);
        Assert.That(_store.Find(run.Id)!.State, Is.EqualTo(IncidentState.Queued), "a short break is normal");

        _clock.Now += TimeSpan.FromMinutes(11);
        desk.Apply(new RuleChanges([], []), rules);
        for (var i = 0; i < 100 && _store.Find(run.Id)!.State != IncidentState.Answered; i++) await Task.Delay(50);
        Assert.That(_store.Find(run.Id)!.Diagnosis!.Summary, Does.Contain("Failed SSH logins: 312").And.Contain("cannot be reached"));
        Assert.That(_store.Find(question.Id)!.State, Is.EqualTo(IncidentState.NeedsYou));

        await stop.CancelAsync();
        Assert.That(async () => await working, Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task A_run_that_failed_makes_room_for_the_next_and_a_silent_one_stays_silent()
    {
        var desk = Desk(new ScriptedModel());
        var own = new AutomationSettings { Name = "own", Task = "Look around", At = "03:00", Report = false };
        var first = desk.Run(own)!;
        await desk.InvestigateAsync(first.Id, default);
        Assert.That(_store.Find(first.Id)!.State, Is.EqualTo(IncidentState.NeedsYou));
        Assert.That(desk.Run(own), Is.Not.Null);
        Assert.That(_store.Find(first.Id)!.State, Is.EqualTo(IncidentState.Answered));
        Sent();

        var quiet = Desk(new ScriptedModel(AllFine));
        await quiet.InvestigateAsync(quiet.Run(new AutomationSettings { Name = "Silent", Kind = Routine.Security, EveryMinutes = 60 })!.Id, default);
        Assert.That(Sent(), Is.Empty);
    }

    private static string Releases(string phase = "active") => $$"""
        { "support-phase": "{{phase}}", "releases": [
          { "release-date": "2027-01-12", "security": false, "runtime": { "version": "10.0.17" } },
          { "release-date": "2026-12-08", "security": true, "runtime": { "version": "10.0.16" } },
          { "release-date": "2026-12-01", "security": true, "runtime": null },
          { "release-date": "2026-11-10", "security": true, "runtime": { "version": "10.0.15" } },
          { "release-date": "2025-09-09", "security": true, "runtime": { "version": "10.0.0-rc.1" } } ] }
        """;

    [Test]
    public void Only_missing_security_fixes_are_a_problem()
    {
        Assert.That(DotNetReleases.ProblemOf(new Version(10, 0, 15), Releases()), Does.Contain(".NET 10.0.15").And.Contain(".NET 10.0.16 has them since 8 December 2026"));
        Assert.That(DotNetReleases.ProblemOf(new Version(10, 0, 16), Releases()), Is.Null);
        Assert.That(DotNetReleases.ProblemOf(new Version(10, 0, 17), Releases("eol")), Does.Contain("no more security fixes"));
    }

    private sealed class Page(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
    }

    private sealed class Announcer : IAnnouncer
    {
        public List<string> Texts { get; } = [];
        public void Announce(string text, bool quiet = false) => Texts.Add(text);
    }

    [Test]
    public async Task An_update_is_told_once_even_after_a_restart()
    {
        var (latest, announcer) = (new LatestSnapshot(), new Announcer());
        async Task<bool> LookAsync(string page)
        {
            using var http = new HttpClient(new Page(page));
            using var watch = new UpdateWatch(c => new DotNetReleases(http).ProblemOfAsync(new Version(10, 0, 15), c), latest, new Told(Path.Combine(_folder.Path, "told.json")), [announcer], NullLogger<UpdateWatch>.Instance);
            return await watch.LookAsync(default);
        }

        Assert.That(await LookAsync(Releases()), Is.True);
        Assert.That(await LookAsync(Releases()), Is.True);
        Assert.That(await LookAsync("<html>"), Is.False);
        Assert.That(announcer.Texts, Has.Count.EqualTo(1));
        Assert.That(latest.UpdateNotice, Does.Contain("10.0.16"), "a failed look does not hide it");
    }
}
