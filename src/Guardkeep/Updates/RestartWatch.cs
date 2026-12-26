using Guardkeep.Fleet;
using Guardkeep.History;
using Guardkeep.Metrics;
using Guardkeep.Platform;

namespace Guardkeep.Updates;

/// <summary>Tells after a restart of the server whether everything came back.</summary>
public sealed class RestartWatch(LatestSnapshot latest, Told told, IEnumerable<IAnnouncer> announcers, ILogger<RestartWatch> logger) : BackgroundService
{
    /// <summary>What starts with the server needs a while.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = Boot.Started.ToLocalTime();
        try
        {
            // The first time, this only remembers.
            var last = told.Last("start");
            var id = Boot.Id();
            if (Boot.IsSame(last, id)) return;
            if (last is not null)
            {
                await Task.Delay(Patience, stoppingToken);
                if (latest.Current is not { } snapshot) return;
                var (text, isFine) = Describe(snapshot, started);
                latest.Restart = new AutomationReport("Restart", DateTimeOffset.UtcNow, text, isFine);
                foreach (var announcer in announcers) announcer.Announce($"{(isFine ? "🟢" : "🟠")} {text}");
            }

            told.Tell("start", id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Whether the server restarted is not known: {Error}", e.Message);
        }
    }

    internal static (string Text, bool IsFine) Describe(Snapshot snapshot, DateTimeOffset started)
    {
        var down = snapshot.Services.Where(s => s.State is not (ServiceState.Running or ServiceState.StoppedOnPurpose)).Select(s => ServiceNames.Plain(s.Name)).Concat(snapshot.Websites.Where(w => !w.Up).Select(w => w.Name)).ToList();
        var what = $"The server {Environment.MachineName} started at {started:yyyy-MM-dd HH:mm}, server time.";
        return down.Count == 0 ? ($"{what} All {snapshot.Services.Count} services and {snapshot.Websites.Count} websites work.", true) : ($"{what} Not working: {string.Join(", ", down)}.", false);
    }
}
