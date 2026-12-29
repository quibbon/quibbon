using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Tests;

/// <summary>Security updates on several servers, one after the other.</summary>
public class RolloutTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private Hub _hub = null!;
    private Announcements _announcements = null!;

    /// <summary>What the servers were asked, in order.</summary>
    private List<string> _calls = null!;

    private sealed class Announcements : IAnnouncer
    {
        public List<(string Text, bool Quiet)> All { get; } = [];
        public void Announce(string text, bool quiet = false) => All.Add((text, quiet));
    }

    private sealed class FakeServer(string name, List<string> calls) : IServer
    {
        public string Preview { get; set; } = $"Install 2 updates on {name}";
        public ActionResult Result { get; set; } = new(true, "2 of 2 security updates are installed.");
        public Action Executed { get; set; } = () => { };
        public TaskCompletionSource? Hold { get; set; }

        public async Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation)
        {
            Assert.That(request.Name, Is.EqualTo("install_security_updates"));
            calls.Add($"{request.Operation} {name}");
            if (request.Operation == ServerOperation.Plan) return Preview is not { Length: 0 } ? ServerResponse.Of(new ActionPreview(Preview)) : ServerResponse.BadRequest with { Message = "No security updates are waiting." };
            Assert.That(request.Text, Is.EqualTo(Preview), "exactly what the person saw");
            if (Hold is not null) await Hold.Task.WaitAsync(cancellation);
            Executed();
            return ServerResponse.Of(Result);
        }
    }

    [SetUp]
    public void SetUp()
    {
        (_folder, _announcements, _calls) = (new TempFolder(), new Announcements(), []);
        _clock.Now = new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);
        _hub = new Hub(Path.Combine(_folder.Path, "servers.json"), null, _clock);
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private string StatePath => Path.Combine(_folder.Path, "rollout.json");

    private static ServerSummary Summary(params OpenIncident[] open) =>
        new("m", "Linux", false, 0, 0, 0, "", true, true, open, [], [new Offer("install_security_updates", "", [])]) { Version = "0.12.0" };

    private static OpenIncident Problem(string id) => new(id, $"Problem {id}", IncidentState.Queued) { CanBeSilent = true };

    private (Member Member, FakeServer Server) Add(string name)
    {
        var server = new FakeServer(name, _calls);
        var member = new Member(name, server) { Summary = Summary(Problem("old")), LastSeen = _clock.Now };
        _hub.Put(member);
        return (member, server);
    }

    /// <param name="read">Whether the hub still hears from the servers while time passes.</param>
    private Rollout New(Func<bool>? read = null) => new(_hub, StatePath, [_announcements], _clock, NullLogger<Rollout>.Instance)
    {
        WaitAsync = (time, _) =>
        {
            _clock.Now += time;
            if (read?.Invoke() != false) foreach (var member in _hub.Members) member.LastSeen = _clock.Now;
            return Task.CompletedTask;
        },
    };

    private static async Task FinishAsync(Rollout rollout)
    {
        for (var i = 0; rollout.State is not { FinishedAt: not null }; i++)
        {
            Assert.That(i, Is.LessThan(500), "It did not finish.");
            await Task.Delay(10);
        }
    }

    private static async Task RunAsync(Rollout rollout, params string[] servers)
    {
        await rollout.StartAsync(default);
        var (id, _) = await rollout.PlanAsync(default);
        Assert.That(rollout.Start(id, servers), Is.Null);
        await FinishAsync(rollout);
        await rollout.StopAsync(default);
    }

    private static string Steps(Rollout rollout) => string.Join(' ', rollout.State!.Servers.Select(s => $"{s.Name}:{s.Step}"));

    [Test]
    public async Task The_servers_follow_each_other_and_the_hub_comes_last()
    {
        Add(Hub.Local);
        var (web1, server) = Add("web1");
        Add("web2");
        Add("web3").Server.Preview = "";
        _hub.Put(new Member("away", new RemoteServer()));
        var old = Add("old").Member;
        old.Summary = old.Summary! with { Version = "0.11.0" };
        // A question of a person is no problem that the updates caused.
        server.Executed = () => web1.Summary = Summary(Problem("old"), new OpenIncident("q", "A question", IncidentState.Investigating));
        using var rollout = New();

        var (_, offers) = await rollout.PlanAsync(default);
        Assert.That(offers.Where(o => o.Problem.Length > 0).Select(o => $"{o.Name}: {o.Problem}"), Is.EqualTo(new[] { "away: It is not connected.", "old: Its Quibbon is too old to be watched afterwards. Update it to 0.12.0 or newer.", "web3: No security updates are waiting." }));
        _calls.Clear();
        await RunAsync(rollout, "local", "web1", "web2");

        Assert.That(_calls.Where(c => c.StartsWith("Execute", StringComparison.Ordinal)), Is.EqualTo(new[] { "Execute web1", "Execute web2", "Execute local" }));
        Assert.That(Steps(rollout), Is.EqualTo("web1:Done web2:Done local:Done"));
        Assert.That(_clock.Now - rollout.State!.StartedAt, Is.GreaterThanOrEqualTo(TimeSpan.FromMinutes(15)), "each is watched for a while");
        Assert.That(_announcements.All.Single().Quiet, Is.True);
    }

    [Test]
    public async Task A_new_problem_stops_the_others()
    {
        var (web1, server) = Add("web1");
        Add("web2");
        server.Executed = () => web1.Summary = Summary(Problem("old"), Problem("new"));
        using var rollout = New();

        await RunAsync(rollout, "web1", "web2");

        Assert.That(Steps(rollout), Is.EqualTo("web1:Failed web2:NotStarted"));
        Assert.That(_calls, Does.Not.Contain("Execute web2"));
        Assert.That(_announcements.All.Single().Text, Does.Contain("Problem new").And.Contain("web2: not started"));
        Assert.That(_announcements.All.Single().Quiet, Is.False);
    }

    [Test]
    public async Task A_server_that_refuses_or_goes_away_stops_the_others()
    {
        Add("web1").Server.Result = new ActionResult(false, "Not run: the server changed.");
        Add("web2");
        using (var refused = New())
        {
            await RunAsync(refused, "web1", "web2");
            Assert.That(Steps(refused), Is.EqualTo("web1:Failed web2:NotStarted"));
        }

        using var gone = New(read: () => false);
        await RunAsync(gone, "web2");
        Assert.That(gone.State!.Servers.Single().Text, Does.Contain("not connected any more"));
    }

    [Test]
    public async Task Only_a_list_that_somebody_has_seen_can_start_and_only_once()
    {
        var (_, server) = Add("web1");
        Add("web2");
        server.Hold = new TaskCompletionSource();
        using var rollout = New();
        await rollout.StartAsync(default);

        Assert.That(rollout.Start("", ["web1"]), Does.Contain("old"));
        var (first, _) = await rollout.PlanAsync(default);
        var (id, _) = await rollout.PlanAsync(default);
        Assert.That(rollout.Start(first, ["web1"]), Does.Contain("old"));
        Assert.That(rollout.Start(id, ["web1", "other"]), Does.Contain("Choose"));
        Assert.That(rollout.Start(id, ["web1", "web2"]), Is.Null);
        Assert.That(rollout.Start(id, ["web1", "web2"]), Does.Contain("already running"));

        for (var i = 0; i < 500 && rollout.State!.Servers[0].Step == RolloutStep.Waiting; i++) await Task.Delay(10);
        Assert.That(rollout.Stop(), Is.True);
        server.Hold.SetResult();
        await FinishAsync(rollout);
        Assert.That(Steps(rollout), Is.EqualTo("web1:Done web2:NotStarted"), "the one that is being updated finishes");
        Assert.That(rollout.Stop(), Is.False);
        await rollout.StopAsync(default);
    }

    [Test]
    public async Task Nothing_goes_on_by_itself_after_a_restart_of_the_hub()
    {
        var (_, server) = Add("web1");
        Add("web2");
        server.Hold = new TaskCompletionSource();
        using (var rollout = New())
        {
            await rollout.StartAsync(default);
            var (id, _) = await rollout.PlanAsync(default);
            Assert.That(rollout.Start(id, ["web1", "web2"]), Is.Null);
            for (var i = 0; i < 500 && !_calls.Contains("Execute web1"); i++) await Task.Delay(10);
            await rollout.StopAsync(default);
        }

        using var again = New();
        Assert.That(Steps(again), Is.EqualTo("web1:Failed web2:NotStarted"));
        Assert.That(again.State!.FinishedAt, Is.Not.Null);
    }

    [Test]
    public async Task A_server_that_answers_oddly_ends_nothing_but_its_own_update()
    {
        var odd = new FakeServer("aaa", _calls) { Result = new ActionResult(true, null!), Preview = "x" };
        _hub.Put(new Member("aaa", odd) { Summary = Summary(), LastSeen = _clock.Now });
        Add("bbb");
        using var rollout = New();
        await rollout.StartAsync(default);
        var plan = await rollout.PlanAsync(default);
        Assert.That(rollout.Start(plan.Id, ["aaa", "bbb"]), Is.Null);
        for (var i = 0; i < 200 && rollout.State is { FinishedAt: null }; i++) await Task.Delay(20);
        Assert.That(rollout.State!.Servers.Select(s => s.Step), Is.EqualTo(new[] { RolloutStep.Done, RolloutStep.Done }));
        for (var i = 0; i < 100 && _announcements.All.Count == 0; i++) await Task.Delay(20);
        Assert.That(rollout.ExecuteTask!.IsFaulted, Is.False, "the hub would stop with it");
        Assert.That(_announcements.All.Single().Text, Does.Contain("bbb: 2 of 2"));

        odd.Preview = null!;
        Assert.That((await rollout.PlanAsync(default)).Offers.Select(o => (o.Name, o.Problem.Length == 0)), Is.EqualTo(new[] { ("aaa", false), ("bbb", true) }));
    }
}
