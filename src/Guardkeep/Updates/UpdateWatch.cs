using Guardkeep.Fleet;

namespace Guardkeep.Updates;

/// <summary>Looks once a day whether the .NET inside Guardkeep misses security fixes, and tells people once per release.</summary>
public sealed class UpdateWatch(Func<CancellationToken, Task<string?>> problem, LatestSnapshot latest, Told told, IEnumerable<IAnnouncer> announcers, ILogger<UpdateWatch> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24), Retry = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The start has enough to do.
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        while (true) await Task.Delay(await LookAsync(stoppingToken) ? Interval : Retry, stoppingToken);
    }

    internal async Task<bool> LookAsync(CancellationToken cancellation)
    {
        try
        {
            latest.UpdateNotice = await problem(cancellation) ?? "";
            if (latest.UpdateNotice.Length > 0 && told.Tell("dotnet", latest.UpdateNotice))
                foreach (var announcer in announcers) announcer.Announce($"🟠 {latest.UpdateNotice}");
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            // What was found before stays true.
            logger.LogInformation("Could not look for updates of .NET: {Error}", e.Message);
            return false;
        }
    }
}
