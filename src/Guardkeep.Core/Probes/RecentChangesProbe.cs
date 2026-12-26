using System.Globalization;
using System.Text;
using Guardkeep.History;

namespace Guardkeep.Probes;

/// <summary>What changed before a problem. It is the first thing that a person would ask.</summary>
public sealed class RecentChangesProbe(ITimeline timeline, TimeProvider clock) : IProbe
{
    public const string CheckName = "recent_changes";
    private const int Most = 20, MostNames = 600;
    private static readonly TimeSpan Back = TimeSpan.FromDays(7);

    public string Name => CheckName;
    public string Description => "What changed on this server in the last days: installed updates, starts of the server, services and containers, containers that were replaced, edited files with settings, and what Guardkeep did. A change shortly before a problem is often its cause, but not always.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) => Describe(await timeline.ReadAsync(fresh: true, cancellation), clock.GetUtcNow());

    internal static string Describe(IReadOnlyList<ServerEvent> all, DateTimeOffset now)
    {
        var recent = all.Where(e => e.LastAt > now - Back).OrderBy(e => e.LastAt).ToList();
        if (recent.Count == 0) return "Guardkeep noticed no change in the last 7 days.";
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"Now it is {now.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Changes of the last 7 days, the latest at the end:\n"));
        if (recent.Count > Most) text.AppendLine(CultureInfo.InvariantCulture, $"({recent.Count - Most} earlier ones are left out)");
        foreach (var e in recent.TakeLast(Most))
        {
            text.Append(CultureInfo.InvariantCulture, $"- {e.LastAt.UtcDateTime:MM-dd HH:mm} ({Ago(now - e.LastAt)}): {e.Title}");
            if (e.Times > 1) text.Append(CultureInfo.InvariantCulture, $", {e.Times} times since {e.At.UtcDateTime:HH:mm}");
            if (e.Kind == EventKind.Action && e.Items.Count > 0) text.Append(CultureInfo.InvariantCulture, $" ({string.Join(", ", e.Items)})");
            else if (e.Items.Count > 1) text.Append(": ").Append(Text.OneLine(string.Join(", ", e.Items), MostNames));
            text.AppendLine();
        }

        return text.ToString();
    }

    private static string Ago(TimeSpan time) => time.TotalMinutes < 1 ? "just now" : time.TotalMinutes < 90 ? $"{time.TotalMinutes:0} minutes ago" : time.TotalHours < 36 ? $"{time.TotalHours:0} hours ago" : $"{time.TotalDays:0} days ago";
}
