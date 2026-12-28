using Guardkeep.Attacks;
using Guardkeep.Fleet;
using Guardkeep.History;
using Guardkeep.Incidents;
using Guardkeep.Metrics;
using Guardkeep.Probes;
using Guardkeep.Rules;

namespace Guardkeep;

/// <summary>The last measurements, for the dashboard, with a short history for its charts.</summary>
public sealed class LatestSnapshot
{
    private const int Keep = 240;
    private readonly Lock _lock = new();
    private readonly Queue<Snapshot> _history = [];

    public Snapshot? Current { get; private set; }

    /// <summary>Why Guardkeep itself needs an update, or empty.</summary>
    public string UpdateNotice { get; set; } = "";

    /// <summary>How the server came back after a restart, or null when it did not restart lately.</summary>
    public AutomationReport? Restart { get; set; }

    /// <summary>What appeared on the server lately, for the hub.</summary>
    public AutomationReport? News { get; set; }

    public string Overview => Current is { } snapshot ? OverviewProbe.Describe(snapshot) : "";

    public void Set(Snapshot snapshot)
    {
        lock (_lock)
        {
            Current = snapshot;
            _history.Enqueue(snapshot);
            if (_history.Count > Keep) _history.Dequeue();
        }
    }

    public IReadOnlyList<Snapshot> History
    {
        get
        {
            lock (_lock) return [.. _history];
        }
    }

    /// <summary>The CPU usage over <see cref="History"/>, each value the average of its part.</summary>
    public IReadOnlyList<double> CpuTrend(int steps)
    {
        var history = History;
        return history.Chunk(Math.Max(1, (int)Math.Ceiling(history.Count / (double)steps))).Select(part => Math.Round(part.Average(s => s.Machine.CpuPercent), 1)).ToList();
    }
}

/// <summary>Measures and applies the rules.</summary>
public sealed class MonitorService(Settings settings, Collector collector, RuleEngine rules, IncidentDesk desk, IncidentStore store, LatestSnapshot latest, AttackWatch attacks, IWatched watched, ILogger<MonitorService> logger, Trends? trends = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        rules.Restore(store.All.Where(i => i.HoldsRule).Select(i => i.RuleKey!));

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.Monitor.IntervalSeconds));
        string? problem = null;
        do
        {
            try
            {
                await watched.SyncAsync(stoppingToken);
                var snapshot = await collector.CollectAsync(stoppingToken);
                latest.Set(snapshot);
                if (attacks.Problem is { } now && now != problem) logger.LogWarning("The logs could not be searched for attacks: {Problem}", now);
                problem = attacks.Problem;
                desk.Apply(rules.Evaluate(snapshot), rules, OverviewProbe.Describe(snapshot));
                desk.FollowAttacks(snapshot.Attacks ?? []);
                await desk.BlockClearAsync(snapshot.Attacks ?? [], stoppingToken);
                trends?.Add(snapshot);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One bad round must not end the monitoring.
                logger.LogError(e, "A monitoring round failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Starts the automations when their time has come.</summary>
public sealed class AutomationService(AutomationSchedule schedule, IncidentDesk desk, LatestSnapshot latest, ILogger<AutomationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            foreach (var automation in schedule.TakeDue())
            {
                try
                {
                    if (desk.Run(automation, latest.Overview, latest.UpdateNotice) is null) logger.LogWarning("Automation {Name} was skipped, because its last run is not finished", automation.Name);
                }
                catch (IOException e)
                {
                    logger.LogError(e, "Automation {Name} could not be started", automation.Name);
                }
            }
        }
    }
}

/// <summary>The incidents of this server and, on a hub, the investigations across servers.</summary>
public sealed class Desks(IReadOnlyList<(IncidentStore Store, IncidentDesk Desk)> all, Func<string, Incident> ask)
{
    public IReadOnlyList<(IncidentStore Store, IncidentDesk Desk)> All => all;

    /// <summary>The desk that has the incident. An unknown incident is refused by whichever is asked.</summary>
    public IncidentDesk Of(string incident) => all.FirstOrDefault(d => d.Store.Find(incident) is not null, all[0]).Desk;

    public Incident? Find(string incident) => all.Select(d => d.Store.Find(incident)).FirstOrDefault(i => i is not null);

    /// <summary>A question that names no server: about all of them on a hub.</summary>
    public Incident Ask(string question) => ask(question);
}

public sealed class InvestigationService(IncidentDesk desk) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => desk.RunAsync(stoppingToken);
}

/// <summary>Writes incidents to the service's own log, where systemd or the Windows event log picks them up.</summary>
public sealed class LogNotifier(ILogger<LogNotifier> logger) : INotifier, IAnnouncer
{
    public bool IsRecord => true;

    public void Announce(string text, bool quiet = false) => logger.LogInformation("{Text}", text);

    public void Notify(Incident incident, string headline, bool askApproval) => logger.LogInformation("Incident {Id} ({Title}): {Headline}", incident.Id, incident.Title, headline);
}
