using Quibbon.Platform;

namespace Quibbon.Incidents;

/// <summary>How many problems the rules identified alone, and for how many the LLM was needed.</summary>
public sealed record ProblemCount(int Rules = 0, int Ai = 0)
{
    public ProblemCount Add(ProblemCount other) => new(Rules + other.Rules, Ai + other.Ai);
}

/// <param name="Today">Since midnight, in the time zone of the server.</param>
/// <param name="Since">When the counting for the total began.</param>
public sealed record ProblemTotals(ProblemCount LastHour, ProblemCount Today, ProblemCount Week, ProblemCount Month, ProblemCount Total, DateTimeOffset Since);

/// <summary>
/// Counts who identified the problems, also of incidents that are long deleted. Each counts for the time when it was found. When the LLM is asked later about
/// one that the rules identified, it moves from one count to the other, as the mark on it does.
/// </summary>
/// <param name="earlier">What was there before there was this book.</param>
public sealed class ProblemBook(string path, TimeProvider clock, Func<IEnumerable<Incident>> earlier)
{
    private static readonly TimeSpan Fine = TimeSpan.FromMinutes(5), FineFor = TimeSpan.FromHours(2), KeepFor = TimeSpan.FromDays(31);

    private sealed record Slot(DateTimeOffset At, ProblemCount Count);

    private sealed record Kept(DateTimeOffset Since, ProblemCount Total, List<Slot> Slots);

    private readonly Lock _lock = new();
    private Kept? _kept = OwnFile.Read<Kept>(path) is { Slots: not null, Total: not null } kept ? kept : null;

    /// <summary>For <see cref="IncidentStore.Changed"/>.</summary>
    public void Follow(Incident? before, Incident after)
    {
        var (was, now) = (CountOf(before), CountOf(after));
        if (was == now) return;
        lock (_lock)
        {
            // The incidents have the change already, and it must not count twice.
            var kept = _kept ?? Begin(earlier().Where(i => i.Id != after.Id).Concat(before is null ? [] : [before]));
            var change = new ProblemCount(now.Rules - was.Rules, now.Ai - was.Ai);
            _kept = Tidy(kept with { Total = kept.Total.Add(change), Slots = [.. kept.Slots, new Slot(after.OpenedAt, change)] });
            OwnFile.Write(path, _kept);
        }
    }

    private static ProblemCount CountOf(Incident? incident) => incident?.IdentifiedBy switch
    {
        IdentifiedBy.Rules => new ProblemCount(Rules: 1),
        IdentifiedBy.Ai => new ProblemCount(Ai: 1),
        _ => new ProblemCount(),
    };

    private Kept Begin(IEnumerable<Incident> incidents)
    {
        var old = incidents.Select(i => new Slot(i.OpenedAt, CountOf(i))).Where(s => s.Count != new ProblemCount()).ToList();
        return Tidy(new Kept(old.Select(s => s.At).Append(clock.GetUtcNow()).Min(), Sum(old), old));
    }

    /// <summary>Two hours in small steps for the last hour, and the rest in hours.</summary>
    private Kept Tidy(Kept kept)
    {
        var now = clock.GetUtcNow();
        return kept with
        {
            Slots = [.. kept.Slots.Where(s => s.At > now - KeepFor).GroupBy(s => Floor(s.At, s.At > now - FineFor ? Fine : TimeSpan.FromHours(1))).Select(g => new Slot(g.Key, Sum(g))).OrderBy(s => s.At)],
        };
    }

    private static DateTimeOffset Floor(DateTimeOffset at, TimeSpan step) => new(at.UtcTicks - at.UtcTicks % step.Ticks, TimeSpan.Zero);

    private static ProblemCount Sum(IEnumerable<Slot> slots) => slots.Aggregate(new ProblemCount(), (sum, s) => sum.Add(s.Count));

    public ProblemTotals Totals
    {
        get
        {
            Kept kept;
            lock (_lock) kept = _kept ?? Begin(earlier());
            var now = clock.GetUtcNow();
            var local = TimeZoneInfo.ConvertTime(now, clock.LocalTimeZone);
            ProblemCount After(DateTimeOffset start) => Sum(kept.Slots.Where(s => s.At >= start));
            return new ProblemTotals(After(now.AddHours(-1)), After(now - local.TimeOfDay), After(now.AddDays(-7)), After(now.AddDays(-30)), kept.Total, kept.Since);
        }
    }
}
