using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Quibbon.Actions;
using Quibbon.Platform;

namespace Quibbon.Fleet;

public enum RolloutStep
{
    Waiting,
    Installing,

    /// <summary>Installed. The hub looks whether something breaks before it goes on.</summary>
    Watching,
    Done,
    Failed,
    NotStarted,
}

public sealed record RolloutServer(string Name, RolloutStep Step, string Text = "");

public sealed record RolloutState(DateTimeOffset StartedAt, IReadOnlyList<RolloutServer> Servers)
{
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>A person wants no further server to start.</summary>
    public bool IsStopping { get; init; }
}

/// <param name="Preview">What the server would install, in its own words.</param>
/// <param name="Problem">Why it cannot be part of it, or empty.</param>
public sealed record RolloutOffer(string Name, string Preview, string Problem);

/// <summary>
/// Installs the security updates of several servers, one after the other, once a person has seen what each would install. Each server plans
/// and runs its own action with its own limits, and refuses if something else would be installed by now. The first problem stops it.
/// </summary>
public sealed class Rollout : BackgroundService
{
    /// <summary>A minute after the updates, a server restarts the services that use them, and a problem has to last before a rule tells of it.</summary>
    private static readonly TimeSpan Settling = TimeSpan.FromMinutes(5);

    /// <summary>The server's Quibbon may be among what restarts.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    /// <summary>The installation itself ends after 40 minutes on the server.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(90);

    private const int LongestPreview = 100_000;
    private const string NotUnderstood = "It sent something that this hub does not understand.";

    /// <summary>Older ones do not say which open incidents are problems that a rule found.</summary>
    private static readonly Version TellsItsProblems = new(0, 12, 0);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);

    private readonly Hub _hub;
    private readonly string _path;
    private readonly IReadOnlyList<IAnnouncer> _announcers;
    private readonly TimeProvider _clock;
    private readonly ILogger<Rollout> _logger;
    private readonly Lock _lock = new();
    private readonly Channel<Dictionary<string, string>> _started = Channel.CreateUnbounded<Dictionary<string, string>>();
    private (string Id, Dictionary<string, string> Previews) _plan = ("", []);

    public Rollout(Hub hub, string path, IEnumerable<IAnnouncer> announcers, TimeProvider clock, ILogger<Rollout> logger)
    {
        (_hub, _path, _announcers, _clock, _logger) = (hub, path, announcers.ToList(), clock, logger);
        if (OwnFile.Read<RolloutState>(path) is not { } state) return;
        State = state.FinishedAt is not null ? state : state with { Servers = [.. state.Servers.Select(AfterRestart)], FinishedAt = clock.GetUtcNow() };
    }

    /// <summary>The one that runs, or the last one.</summary>
    public RolloutState? State { get; private set; }

    /// <summary>Lets a test pass the time.</summary>
    internal Func<TimeSpan, CancellationToken, Task> WaitAsync { get; init; } = Task.Delay;

    /// <summary>Nothing goes on by itself after a restart, because nobody watched in between.</summary>
    private static RolloutServer AfterRestart(RolloutServer server) => server.Step switch
    {
        RolloutStep.Installing => server with { Step = RolloutStep.Failed, Text = "Quibbon restarted on the hub in the meantime. Whether the updates were installed is in the audit log of the server." },
        RolloutStep.Watching => server with { Step = RolloutStep.Done, Text = $"{server.Text} Quibbon restarted on the hub in the meantime, so the minutes afterwards were not watched." },
        RolloutStep.Waiting => server with { Step = RolloutStep.NotStarted },
        _ => server,
    };

    /// <summary>Asks every server what it would install. Nothing changes.</summary>
    /// <returns>The id with which exactly this can be started.</returns>
    public async Task<(string Id, IReadOnlyList<RolloutOffer> Offers)> PlanAsync(CancellationToken cancellation)
    {
        // The hub comes last: it may restart itself, and should not do so in the middle.
        var offers = await Task.WhenAll(_hub.Members.OrderBy(m => m.Name == Hub.Local).Select(m => AskAsync(m, cancellation)));
        var plan = (RandomNumberGenerator.GetHexString(16, lowercase: true), offers.Where(o => o.Problem.Length == 0).ToDictionary(o => o.Name, o => o.Preview));
        lock (_lock) _plan = plan;
        return (plan.Item1, offers);
    }

    private static async Task<RolloutOffer> AskAsync(Member member, CancellationToken cancellation)
    {
        if (ProblemOf(member) is { } problem) return new RolloutOffer(member.Name, "", problem);
        try
        {
            var response = await member.Server.CallAsync(new ServerRequest(ServerOperation.Plan, InstallSecurityUpdatesAction.ActionName), cancellation);
            if (!response.IsOk) return new RolloutOffer(member.Name, "", response.Message is { Length: > 0 } reason ? reason : "It did not answer.");
            return response.Read<ActionPreview>().Preview is { Length: > 0 and <= LongestPreview } preview ? new RolloutOffer(member.Name, preview, "") : new RolloutOffer(member.Name, "", NotUnderstood);
        }
        catch (JsonException)
        {
            return new RolloutOffer(member.Name, "", NotUnderstood);
        }
    }

    private static string? ProblemOf(Member member) =>
        !member.IsOnline ? "It is not connected."
        : !member.IsManaged ? "It lets the hub look but not change anything (fleet.access)."
        : !Version.TryParse(member.Summary!.Version, out var version) || version < TellsItsProblems ? $"Its Quibbon is too old to be watched afterwards. Update it to {TellsItsProblems} or newer."
        : member.Summary.Actions.All(a => a.Name != InstallSecurityUpdatesAction.ActionName) ? "It has no action for security updates, or it is switched off there."
        : null;

    /// <param name="id">Of what the person has seen.</param>
    /// <returns>Why it cannot start, or null when it did.</returns>
    public string? Start(string id, IReadOnlyCollection<string> servers)
    {
        lock (_lock)
        {
            if (State is { FinishedAt: null }) return "The updates are already running.";
            if (id.Length == 0 || id != _plan.Id) return "This list is old. Look for updates again.";
            var chosen = _plan.Previews.Where(p => servers.Contains(p.Key)).ToList();
            if (chosen.Count == 0 || chosen.Count != servers.Distinct().Count()) return "Choose servers from the list.";
            _plan = ("", []);
            Save(new RolloutState(_clock.GetUtcNow(), chosen.Select(c => new RolloutServer(c.Key, RolloutStep.Waiting)).ToList()));
            _started.Writer.TryWrite(chosen.ToDictionary(c => c.Key, c => c.Value));
            return null;
        }
    }

    /// <summary>The server that is being updated still finishes.</summary>
    public bool Stop()
    {
        lock (_lock)
        {
            if (State is not { FinishedAt: null }) return false;
            Save(State with { IsStopping = true });
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var previews in _started.Reader.ReadAllAsync(stoppingToken)) await RunAsync(previews, stoppingToken);
    }

    private async Task RunAsync(Dictionary<string, string> previews, CancellationToken cancellation)
    {
        foreach (var name in State!.Servers.Select(s => s.Name).ToList())
        {
            if (State.IsStopping) break;
            string? problem;
            try
            {
                problem = await UpdateAsync(name, previews[name], cancellation);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "The updates of {Server} failed", name);
                problem = $"Unexpected error: {e.Message}";
            }

            if (problem is null) continue;
            Set(name, RolloutStep.Failed, problem);
            break;
        }

        lock (_lock) Save(State with { FinishedAt = _clock.GetUtcNow(), Servers = [.. State.Servers.Select(s => s.Step == RolloutStep.Waiting ? s with { Step = RolloutStep.NotStarted } : s)] });
        var fine = State.Servers.All(s => s.Step == RolloutStep.Done);
        var text = $"{(fine ? "🟢 The security updates are done." : "🟠 The security updates did not reach all servers.")}\n" + string.Join('\n', State.Servers.Select(s => $"{s.Name}: {(s.Step == RolloutStep.NotStarted ? "not started" : Text.OneLine(s.Text, 400))}"));
        foreach (var announcer in _announcers) announcer.Announce(text, quiet: fine);
    }

    /// <returns>Why no other server may follow, or null.</returns>
    private async Task<string?> UpdateAsync(string name, string preview, CancellationToken cancellation)
    {
        if (_hub.Find(name) is not { } member) return "It was removed from the hub.";
        if (ProblemOf(member) is { } problem) return problem;
        var before = member.Summary!.Open.Select(i => i.Id).ToHashSet();
        Set(name, RolloutStep.Installing);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Longest);
        ServerResponse response;
        try
        {
            response = await member.Server.CallAsync(new ServerRequest(ServerOperation.Execute, InstallSecurityUpdatesAction.ActionName) { Text = preview, By = "dashboard" }, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return $"It has not finished in {Longest.TotalMinutes:0} minutes. The updates may have been installed.";
        }

        if (!response.IsOk) return response.Status == ServerResponse.Lost ? $"{response.Message} The updates may have been installed." : response.Message;
        var result = response.Read<ActionResult>();
        result = result with { Message = Text.Truncate(result.Message ?? "", 4000) };
        if (!result.Succeeded) return result.Message;

        if (!member.Summary.DryRun)
        {
            Set(name, RolloutStep.Watching, result.Message);
            if (await WatchAsync(member, before, cancellation) is { } trouble) return $"{result.Message} {trouble}";
        }

        Set(name, RolloutStep.Done, result.Message);
        return null;
    }

    /// <returns>What went wrong after the updates, or null.</returns>
    private async Task<string?> WatchAsync(Member member, HashSet<string> before, CancellationToken cancellation)
    {
        var start = _clock.GetUtcNow();
        while (true)
        {
            await WaitAsync(Pause, cancellation);
            // Only a problem that a rule found can be silent. The others are questions of people and scheduled tasks, or attacks.
            if (member.Summary!.Open.FirstOrDefault(i => i is { CanBeSilent: true, IsSilent: false } && !before.Contains(i.Id)) is { } incident) return $"Then a new problem appeared: {Text.OneLine(incident.Title, 200)}.";
            if (member.IsOnline && member.LastSeen >= start + Settling) return null;
            if (_clock.GetUtcNow() >= start + Patience) return "Then it was not connected any more.";
        }
    }

    private void Set(string name, RolloutStep step, string text = "")
    {
        lock (_lock) Save(State! with { Servers = [.. State.Servers.Select(s => s.Name == name ? new RolloutServer(name, step, text) : s)] });
    }

    private void Save(RolloutState state) => OwnFile.Write(_path, State = state);
}
