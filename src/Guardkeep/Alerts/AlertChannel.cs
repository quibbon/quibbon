using System.Threading.Channels;
using Guardkeep.Fleet;
using Guardkeep.Incidents;

namespace Guardkeep.Alerts;

/// <param name="Level"><c>ok</c>, <c>warning</c> or <c>problem</c>.</param>
/// <param name="Incident">The id of the incident, or empty.</param>
public sealed record Alert(string Title, string Text, string Level, string Incident)
{
    private const int MaxText = 3000;

    public static Alert Of(Incident incident, string headline, bool askApproval)
    {
        var parts = new List<string> { headline };
        if (headline.StartsWith("New problem", StringComparison.Ordinal)) parts.Add(incident.Entries[0].Text);
        if (askApproval || headline == "Report" || headline.StartsWith("Diagnosis", StringComparison.Ordinal))
        {
            if (incident.Diagnosis is { } diagnosis) parts.Add(diagnosis.Describe());
            else if (incident.State == IncidentState.NeedsYou) parts.Add(incident.Entries[^1].Text);
            parts.AddRange(incident.Proposals.Where(p => p.State == ProposalState.Pending).Select(p => $"Proposed: {p.Preview}"));
            if (askApproval) parts.Add("You can approve or decline this on the dashboard.");
        }

        var level = incident.State == IncidentState.Resolved || incident.IsQuiet ? "ok" : incident.Diagnosis?.Severity == "high" ? "problem" : "warning";
        return new Alert(Guardkeep.Text.OneLine(incident.Title, 150), Guardkeep.Text.Truncate(string.Join("\n\n", parts), MaxText), level, incident.Id);
    }

    public static Alert Of(string text, bool quiet)
    {
        // Announcements start with a coloured circle.
        var plain = text.TrimStart([.. "🟢🟠🔴 "]);
        return new Alert(Guardkeep.Text.OneLine(plain.Split('\n')[0], 150), Guardkeep.Text.Truncate(plain, MaxText), quiet || text.StartsWith("🟢", StringComparison.Ordinal) ? "ok" : text.StartsWith("🔴", StringComparison.Ordinal) ? "problem" : "warning", "");
    }
}

/// <summary>Sends alerts somewhere, one after the other in the background, so that a slow receiver never holds up an incident.</summary>
public abstract class AlertChannel(string name, ILogger logger) : BackgroundService, INotifier, IAnnouncer
{
    private static readonly TimeSpan[] Waits = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];
    private readonly Channel<Alert> _queue = Channel.CreateBounded<Alert>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest });

    public string Name => name;

    public void Notify(Incident incident, string headline, bool askApproval) => _queue.Writer.TryWrite(Alert.Of(incident, headline, askApproval));

    public void Announce(string text, bool quiet = false) => _queue.Writer.TryWrite(Alert.Of(text, quiet));

    /// <exception cref="IOException">It was not delivered. The message holds no secrets.</exception>
    public abstract Task SendAsync(Alert alert, CancellationToken cancellation);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var alert in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await SendAsync(alert, stoppingToken);
                    break;
                }
                catch (IOException e)
                {
                    logger.LogWarning("An alert was not sent by {Channel} (attempt {Attempt}): {Error}", name, attempt + 1, e.Message);
                    if (attempt == Waits.Length) break;
                    await Task.Delay(Waits[attempt], stoppingToken);
                }
            }
        }
    }
}
