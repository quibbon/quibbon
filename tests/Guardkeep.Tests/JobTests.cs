using System.Net;
using System.Text;
using System.Text.Json;
using Guardkeep.Actions;
using Guardkeep.Fleet;
using Guardkeep.Incidents;
using Guardkeep.Probes;
using Guardkeep.Rules;
using Guardkeep.Watches;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Guardkeep.Tests;

public class JobTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private JobBook _book = null!;

    private string FilePath => Path.Combine(_folder.Path, "jobs.json");

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _book = new JobBook(FilePath, _clock);
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private Job Nightly(string name = "import") => _book.Save(new JobChange("", name, 24 * 60, 60));

    private IReadOnlyList<Finding> Wrong() => new JobWatch(_book, _clock).Read().Findings;

    [Test]
    public void A_job_that_does_not_report_is_found_and_one_that_does_is_fine()
    {
        var job = Nightly();
        _clock.Now += TimeSpan.FromHours(24.5);
        Assert.That(Wrong(), Is.Empty);
        _clock.Now += TimeSpan.FromHours(1);
        Assert.That(Wrong().Single().Title, Is.EqualTo("Job import did not report"));
        Assert.That(Wrong().Single().Details, Does.Contain("no report yet"));

        Assert.That(_book.Report(job.Key, "0"), Is.True);
        Assert.That(Wrong(), Is.Empty);
        _clock.Now += TimeSpan.FromHours(26);
        Assert.That(Wrong().Single().Details, Does.Contain("last report 26 hours ago"));
    }

    [Test]
    public void A_job_that_failed_is_found_until_it_ends_well()
    {
        var job = Nightly();
        foreach (var code in new[] { "1", "TERM" })
        {
            _book.Report(job.Key, code);
            Assert.That(Wrong().Single(), Has.Property("Title").EqualTo("Job import failed").And.Property("Details").Contains($"ended with {code}"));
        }

        _book.Report(job.Key, "");
        Assert.That(Wrong(), Is.Empty);
        Assert.That(new JobWatch(_book, _clock).Read().Lines.Single(), Is.EqualTo("Job import: last report 0 minutes ago"));
    }

    [Test]
    public void Jobs_are_kept_and_a_change_keeps_the_key()
    {
        var job = Nightly();
        _book.Report(job.Key, "3");
        _book = new JobBook(FilePath, _clock);
        Assert.That(_book.All.Single(), Has.Property("LastCode").EqualTo("3").And.Property("Key").EqualTo(job.Key));

        _clock.Now += TimeSpan.FromDays(3);
        Assert.That(_book.Save(new JobChange(job.Id, "Import", 60, 5)).Key, Is.EqualTo(job.Key));
        Assert.That(Wrong().Single().Title, Does.Contain("failed"), "the time counts from the change");
        Assert.That(_book.Remove(job.Id)!.Name, Is.EqualTo("Import"));
        Assert.That(_book.Remove(job.Id), Is.Null);
        Assert.That(_book.Report(job.Key, "0"), Is.False);
    }

    [Test]
    public void What_makes_no_sense_is_refused()
    {
        Nightly();
        JobChange[] wrong =
        [
            new("", "", 60, 5), new("", "a\nb", 60, 5), new("", new string('x', 61), 60, 5), new("", "IMPORT", 60, 5), new("none", "x", 60, 5), new("", "x", 0, 5), new("", "x", 60, 0), new("", "x", double.NaN, 5), new("", "x", 60, double.PositiveInfinity),
        ];
        foreach (var change in wrong) Assert.That(() => _book.Save(change), Throws.TypeOf<RejectedException>(), change.ToString());
        Assert.That(_book.All, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_missing_job_is_a_problem_on_which_nothing_runs_by_itself()
    {
        Nightly();
        _clock.Now += TimeSpan.FromDays(2);
        var watch = new WatchResult(JobWatch.Name, Wrong(), []);
        var snapshot = new Metrics.Snapshot(_clock.Now, new Metrics.MachineMetrics(1, 100, 90, [], 0, 0), [], []) { Watches = [watch] };
        var problem = new RuleEngine(new MonitorSettings(), 0).Evaluate(snapshot).Opened.Single();
        Assert.That(problem.MayActAlone, Is.False);
        Assert.That(AlertSwitches.Topics.Single(t => t.Keys.Any(k => problem.Key.StartsWith(k, StringComparison.Ordinal))).Id, Is.EqualTo("backups"));
    }

    [Test]
    public async Task A_job_reports_without_a_login_and_nobody_else_learns_its_key()
    {
        var job = Nightly();
        var settings = new Settings();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_book);
        DashboardAuth.AddTo(builder.Services, "0123456789abcdef", new string('t', 48));
        await using var app = builder.Build();
        Dashboard.Map(app, new string('t', 48));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        Assert.That((await http.GetAsync($"/job/{job.Key}/2")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(_book.All.Single().LastCode, Is.EqualTo("2"));
        Assert.That((await http.PostAsync($"/job/{job.Key}", null)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(_book.All.Single().HasFailed, Is.False);
        Assert.That((await http.GetAsync($"/job/{new string('0', 32)}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await http.GetAsync($"/job/{job.Key}/%3Cb%3E")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        Assert.That((await http.PostAsync("/api/servers/local/jobs", body)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var store = new IncidentStore(Path.Combine(_folder.Path, "incidents.json"));
        var (audit, probes) = (new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), new ProbeCatalog([]));
        var harness = new Harness([], settings.Harness, audit, _clock);
        using var keeper = new WatchedKeeper(settings, new WatchedList(settings, Path.Combine(_folder.Path, "watched.json")), new FakeServices(), _ => Task.FromResult(new FoundHere([], [], null, [])), (_, _) => { });
        var server = new LocalServer(settings, new LatestSnapshot(), store, new IncidentDesk(store, probes, new FirstChecks(settings), harness, new ScriptedModel(), settings.Llm, [], _clock), probes, harness,
            new BlockList(new FakeFirewall(), Path.Combine(_folder.Path, "blocks.json"), audit, _clock), new AutomationSchedule([], _ => null, _clock), watched: keeper, jobs: _book);
        var state = (await server.CallAsync(new ServerRequest(ServerOperation.State), default)).Json;
        Assert.That(state, Does.Contain(job.Id).And.Not.Contain(job.Key));
        Assert.That((await server.CallAsync(new ServerRequest(ServerOperation.ShowJob, job.Id), default)).Json, Does.Contain(job.Key));
        var saved = await server.CallAsync(new ServerRequest(ServerOperation.SaveJob) { Text = JsonSerializer.Serialize(new { id = "", name = "second", everyMinutes = 60, lateMinutes = 5 }) }, default);
        Assert.That(saved.Json, Does.Contain($"/job/{_book.All[1].Key}/"));
        settings.Monitor.ChangeOnDashboard = false;
        Assert.That((await server.CallAsync(new ServerRequest(ServerOperation.RemoveJob, job.Id), default)).Status, Is.EqualTo(400));
    }
}
