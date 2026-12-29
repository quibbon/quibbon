using System.Globalization;
using Quibbon.Fleet;
using Quibbon.Updates;

namespace Quibbon.Accounts;

/// <summary>Tells the team, and the people of a client, before something ends for the client. Each thing once.</summary>
/// <param name="alerts">Null: the people of clients have no address of their own, so they get no alerts.</param>
public sealed class ClientCare(ClientBook clients, ClientUse use, Told told, IEnumerable<IAnnouncer> announcers, ClientAlerts? alerts, TimeProvider clock, ILogger<ClientCare> logger) : BackgroundService
{
    private const int Soon = 80, All = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (use.IsLost) Announce("The file with the AI use of the clients could not be read. It was put aside, and this month is counted from 0 again.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                Look();
            }
            catch (Exception e)
            {
                logger.LogError(e, "Looking after the limits of the clients failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal void Look()
    {
        foreach (var client in clients.All) LookAtAi(client);
    }

    private void LookAtAi(Client client)
    {
        var month = use.Of(client.Id);
        if (client.AmountIn(month.Month) is not { } amount || amount == 0) return;
        // Estimates for what still runs may turn out lower, and nobody should hear twice.
        var percent = (month with { Counted = month.Counted - month.Begun }).PercentOf(amount);
        var level = percent >= All ? All : percent >= Soon ? Soon : 0;
        var subject = $"client-ai:{client.Id}";
        var before = told.Last(subject)?.Split(' ') is [var its, var last] && its == month.Month && int.TryParse(last, CultureInfo.InvariantCulture, out var number) ? number : 0;
        // After more was granted, it can get there again, which is news again.
        if (!told.Tell(subject, string.Create(CultureInfo.InvariantCulture, $"{month.Month} {level}")) || level <= before) return;
        Announce(level == All ? $"The client {client.Name} has used all of its AI for this month. Problems on its servers are still found and told, but the hub's AI does not look at them until {ClientAi.Day(month.ResetsOn)}. Under People, you can grant more."
            : $"The client {client.Name} has used {percent}% of its AI for this month, which lasts until {ClientAi.Day(month.ResetsOn)}. Under People, you can grant more.");
        if (before < Soon) alerts?.Tell(new ClientMessage(ClientNews.AiSoon, client.Id, "", "", "", "", clock.GetUtcNow()) { Percent = percent, Day = month.ResetsOn });
    }

    private void Announce(string text)
    {
        foreach (var announcer in announcers) announcer.Announce($"🟠 {Environment.MachineName.ToLowerInvariant()}: {text}");
    }
}
