using System.Globalization;
using Guardkeep.Metrics;
using Guardkeep.Platform;

namespace Guardkeep.History;

public sealed record DiskHour(long UsedBytes, long TotalBytes);

/// <param name="Checks">How often the website was asked.</param>
/// <param name="Ms">How long an answer took, on average.</param>
public sealed record SiteHour(int Checks, int Up, double Ms);

/// <summary>What was measured in one hour: averages, and the disks as they were at the end.</summary>
public sealed record Hour(DateTimeOffset At, int Rounds, double Cpu, double HighestCpu, double Memory, double NetworkIn, double NetworkOut)
{
    public Dictionary<string, DiskHour> Disks { get; init; } = [];
    public Dictionary<string, SiteHour> Websites { get; init; } = [];

    internal static DateTimeOffset Of(DateTimeOffset time) => new(time.UtcDateTime.Date.AddHours(time.UtcDateTime.Hour), TimeSpan.Zero);

    internal Hour With(Snapshot snapshot)
    {
        var machine = snapshot.Machine;
        double Average(double before, double now) => (before * Rounds + now) / (Rounds + 1);
        var sites = new Dictionary<string, SiteHour>(Websites);
        foreach (var site in snapshot.Websites)
        {
            var before = sites.GetValueOrDefault(site.Name) ?? new SiteHour(0, 0, 0);
            // How long it took to fail says nothing about the website.
            sites[site.Name] = new SiteHour(before.Checks + 1, before.Up + (site.Up ? 1 : 0), site.Up ? (before.Ms * before.Up + site.LatencyMs) / (before.Up + 1) : before.Ms);
        }

        return new Hour(At, Rounds + 1, Average(Cpu, machine.CpuPercent), Math.Max(HighestCpu, machine.CpuPercent), Average(Memory, machine.MemoryPercent), Average(NetworkIn, machine.NetworkInBytesPerSecond), Average(NetworkOut, machine.NetworkOutBytesPerSecond))
        {
            Disks = machine.Disks.ToDictionary(d => d.Name, d => new DiskHour(d.TotalBytes - d.FreeBytes, d.TotalBytes)),
            Websites = sites,
        };
    }
}

/// <summary>When a disk is full if it goes on growing like in the last days.</summary>
public sealed record DiskForecast(string Name, double Days, long BytesPerDay)
{
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"full in about {Span(Days)}, because it grows by about {Text.Size(BytesPerDay)} a day");

    /// <summary>A forecast is never exact, so it does not look so.</summary>
    public static string Span(double days) => days < 1 ? "a day" : Math.Round(days) is var whole && whole <= 1 ? "a day" : string.Create(CultureInfo.InvariantCulture, $"{whole:0} days");
}

/// <summary>Keeps the measurements of the last weeks, one value for each hour, and tells from them when a disk will be full.</summary>
public sealed class Trends
{
    /// <summary>A crash loses no more than this.</summary>
    private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(15);

    /// <summary>With less, one large file would look like growth.</summary>
    private const int LeastHours = 5 * 24;
    private const int RecentHours = 2 * 24;
    private const int LookBackDays = 7;

    /// <summary>Whatever is further away than this is no forecast but a guess.</summary>
    private const double MostDays = 60;

    private readonly string? _path;
    private readonly TimeSpan _keep;
    private readonly Lock _lock = new();
    private readonly List<Hour> _hours;
    private DateTimeOffset _saved;

    /// <param name="path">Null: nothing is kept on the disk.</param>
    public Trends(string? path, int days)
    {
        _path = path;
        _keep = TimeSpan.FromDays(days);
        _hours = (path is null ? null : OwnFile.Read<List<Hour>>(path))?.Where(h => h is { Disks: not null, Websites: not null }).OrderBy(h => h.At).ToList() ?? [];
        Forecasts = Foresee(_hours);
    }

    public IReadOnlyList<DiskForecast> Forecasts { get; private set; }

    /// <summary>The oldest first. Hours in which the server was off are missing.</summary>
    public IReadOnlyList<Hour> Hours
    {
        get
        {
            lock (_lock) return [.. _hours];
        }
    }

    public void Add(Snapshot snapshot)
    {
        lock (_lock)
        {
            var at = Hour.Of(snapshot.At);
            // After the clock was set back, the hours that have not happened yet are wrong.
            _hours.RemoveAll(h => h.At > at || h.At < at - _keep);
            var isNew = _hours.Count == 0 || _hours[^1].At != at;
            if (isNew) _hours.Add(new Hour(at, 0, 0, 0, 0, 0, 0));
            _hours[^1] = _hours[^1].With(snapshot);
            if (isNew) Forecasts = Foresee(_hours);
            if (snapshot.At - _saved < SaveEvery && snapshot.At >= _saved) return;
            _saved = snapshot.At;
            if (_path is not null) AtomicFile.Write(_path, System.Text.Json.JsonSerializer.Serialize(_hours, System.Text.Json.JsonSerializerOptions.Web));
        }
    }

    internal static IReadOnlyList<DiskForecast> Foresee(IReadOnlyList<Hour> hours)
    {
        if (hours.Count == 0) return [];
        var recent = hours.Where(h => h.At > hours[^1].At.AddDays(-LookBackDays)).ToList();
        var found = new List<DiskForecast>();
        foreach (var (name, now) in hours[^1].Disks)
        {
            // A disk that was made larger, or another one at the same place, begins anew.
            var points = recent.AsEnumerable().Reverse().TakeWhile(h => h.Disks.TryGetValue(name, out var disk) && disk.TotalBytes == now.TotalBytes).Reverse().Select(h => (h.At, Used: h.Disks[name].UsedBytes)).ToList();
            if (points.Count < LeastHours) continue;
            // It must still grow: a cleanup or the end of a large copy changes everything.
            var perDay = Math.Min(Growth(points), Growth(points.TakeLast(RecentHours).ToList()) * 2);
            if (perDay <= 0) continue;
            var days = (now.TotalBytes - now.UsedBytes) / perDay;
            if (days <= MostDays) found.Add(new DiskForecast(name, days, (long)perDay));
        }

        return found;
    }

    /// <summary>
    /// The median of all slopes between two points (Theil and Sen), which a few large files or one cleanup do not change. Only the same hour
    /// of different days is compared, because many disks fill up and are cleaned again each day.
    /// </summary>
    private static double Growth(IReadOnlyList<(DateTimeOffset At, long Used)> points)
    {
        var known = points.ToDictionary(p => p.At, p => p.Used);
        var slopes = new List<double>();
        foreach (var (at, used) in points)
            for (var days = 1; days <= LookBackDays; days++)
                if (known.TryGetValue(at.AddDays(days), out var later)) slopes.Add((double)(later - used) / days);
        slopes.Sort();
        return slopes.Count == 0 ? 0 : slopes[slopes.Count / 2];
    }
}
