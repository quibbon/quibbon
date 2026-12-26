using System.Globalization;
using System.Text;
using Guardkeep.History;

namespace Guardkeep.Probes;

/// <summary>Tells the LLM whether something is new or has grown for weeks.</summary>
public sealed class HistoryProbe(Trends? trends = null) : IProbe
{
    public const string CheckName = "history";
    private const int Days = 14;

    public string Name => CheckName;
    public string Description => "CPU, memory, disks and websites of each of the last 14 days and of the last 12 hours. Shows whether something is new or has grown for a long time.";
    public IReadOnlyList<Parameter> Parameters => [];
    public bool IsOffered => trends?.Hours.Count > 1;

    public Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) => Task.FromResult(trends is null ? "" : Describe(trends.Hours, trends.Forecasts));

    internal static string Describe(IReadOnlyList<Hour> hours, IReadOnlyList<DiskForecast> forecasts)
    {
        if (hours.Count == 0) return "Nothing was measured yet.";
        var text = new StringBuilder("Each day (UTC), the latest at the end:\n");
        foreach (var day in hours.GroupBy(h => h.At.Date).TakeLast(Days)) Line(text, day.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), [.. day]);
        text.Append("The last hours:\n");
        foreach (var hour in hours.TakeLast(12)) Line(text, hour.At.ToString("HH:mm", CultureInfo.InvariantCulture), [hour]);
        foreach (var forecast in forecasts) text.Append(CultureInfo.InvariantCulture, $"Disk {forecast.Name}: {forecast.Describe()}\n");
        return text.ToString();
    }

    private static void Line(StringBuilder text, string when, List<Hour> hours)
    {
        text.Append(CultureInfo.InvariantCulture, $"{when}: CPU {hours.Average(h => h.Cpu):0}% (highest {hours.Max(h => h.HighestCpu):0}%), memory {hours.Average(h => h.Memory):0}%");
        foreach (var (name, disk) in hours[^1].Disks) text.Append(CultureInfo.InvariantCulture, $", disk {name} {Text.Size(disk.UsedBytes)} of {Text.Size(disk.TotalBytes)}");
        foreach (var site in hours.SelectMany(h => h.Websites).GroupBy(s => s.Key, s => s.Value))
        {
            var (checks, up) = (site.Sum(s => s.Checks), site.Sum(s => s.Up));
            text.Append(CultureInfo.InvariantCulture, $", {site.Key} {(up == checks ? "always up" : $"up {Math.Floor(1000.0 * up / checks) / 10:0.0}%")}{(up == 0 ? "" : $" {site.Sum(s => s.Ms * s.Up) / up:0} ms")}");
        }

        text.Append('\n');
    }
}
