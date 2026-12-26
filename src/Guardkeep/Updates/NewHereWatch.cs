using Guardkeep.Fleet;
using Guardkeep.Helper;
using Guardkeep.Platform;
using Guardkeep.Watches;

namespace Guardkeep.Updates;

/// <summary>Looks now and then whether something new runs here, and asks once whether it should be watched.</summary>
public sealed class NewHereWatch(Settings settings, IWatched watched, NewHere news, LatestSnapshot latest, IEnumerable<IAnnouncer> announcers, ILogger<NewHereWatch> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // What starts with the server needs a while.
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        using var timer = new PeriodicTimer(Every);
        string? problem = null;
        do
        {
            try
            {
                var found = await watched.LookAsync(stoppingToken);
                Tell(news.Take(found.WithoutKnown(settings)));
                var now = found.Notes.Count > 0 ? string.Join(' ', found.Notes) : null;
                if (now is not null && now != problem) logger.LogWarning("Whether something new runs here is not known: {Problem}", now);
                problem = now;
            }
            catch (Exception e) when (e is HelperException or RejectedException or ProcessFailedException or IOException or UnauthorizedAccessException)
            {
                if (e.Message != problem) logger.LogWarning("Whether something new runs here is not known: {Problem}", e.Message);
                problem = e.Message;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Tell(IReadOnlyList<NewThing> added)
    {
        if (added.Count == 0) return;
        var text = $"{string.Join('\n', added.Take(10).Select(t => $"{Text.OneLine(t.Title, 200)}."))}\nIt is not watched yet. The dashboard asks whether it should be.";
        latest.News = new AutomationReport("New on this server", DateTimeOffset.UtcNow, text, true);
        foreach (var announcer in announcers) announcer.Announce($"🟢 {text}", quiet: true);
    }
}
