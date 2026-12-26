using System.Globalization;
using Guardkeep.Updates;

namespace Guardkeep.Fleet;

/// <summary>
/// The hub tells when a server is gone, but nobody would tell when the hub is. So each joined server watches its hub, which asks it
/// something every few seconds.
/// </summary>
/// <param name="lastHeard">When the hub last asked something, or null when it has not since the start.</param>
/// <param name="isOnline">Whether this server has internet access. If not, the hub is not to blame, and no message would get out.</param>
public sealed class HubWatch(FleetSettings settings, Func<DateTimeOffset?> lastHeard, Func<CancellationToken, Task<bool>> isOnline, Told told, IEnumerable<IAnnouncer> announcers, TimeProvider clock, ILogger<HubWatch> logger) : BackgroundService
{
    private const string Subject = "hub";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>Longer than this between two looks: the server was asleep, or its clock was set.</summary>
    private static readonly TimeSpan Asleep = TimeSpan.FromMinutes(3);

    // With the id, so that another hub starts anew.
    private readonly string _here = $"here {settings.Hub}", _away = $"away {settings.Hub}";
    private DateTimeOffset _since = clock.GetUtcNow(), _looked = clock.GetUtcNow();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await LookAsync(stoppingToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Whether the hub is there could not be remembered: {Error}", e.Message);
            }
        }
    }

    internal async Task LookAsync(CancellationToken cancellation)
    {
        var now = clock.GetUtcNow();
        if ((now - _looked).Duration() > Asleep) _since = now;
        _looked = now;
        if (lastHeard() is { } at && at > _since)
        {
            _since = at;
            var wasAway = told.Last(Subject) == _away;
            if (told.Tell(Subject, _here) && wasAway) Announce($"🟢 {Environment.MachineName}: the hub is connected again.");
            return;
        }

        // A hub that never came may not be set up yet.
        if (now - _since < TimeSpan.FromMinutes(settings.HubAwayMinutes) || told.Last(Subject) != _here) return;
        if (!await isOnline(cancellation))
        {
            _since = clock.GetUtcNow();
            return;
        }

        told.Tell(Subject, _away);
        Announce(string.Create(CultureInfo.InvariantCulture, $"🔴 {Environment.MachineName} has not heard from the hub for {settings.HubAwayMinutes:0.#} min. The hub or its network may be down, or a firewall is in the way. Until it is back, it sends no alerts for the servers that rely on it. If you disconnected this server on purpose, run leave-hub here."));
    }

    private void Announce(string text)
    {
        foreach (var announcer in announcers) announcer.Announce(text);
    }
}
