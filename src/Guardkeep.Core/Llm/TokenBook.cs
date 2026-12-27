using Guardkeep.Incidents;
using Guardkeep.Platform;

namespace Guardkeep.Llm;

/// <summary>What the LLM used on one server, for the dashboard.</summary>
/// <param name="Today">Since midnight, in the time zone of the server.</param>
/// <param name="Since">When the counting for the total began.</param>
public sealed record TokenTotals(TokenCount LastHour, TokenCount Today, TokenCount Week, TokenCount Month, TokenCount Total, DateTimeOffset Since);

/// <summary>
/// Counts the tokens of every answer, also of incidents that are long deleted. An answer that comes from the LLM of the hub counts for the
/// server that asked, so the sum over all servers is right.
/// </summary>
/// <param name="earlier">What was used before there was this book, from the incidents that are still there.</param>
public sealed class TokenBook(string path, TimeProvider clock, Func<IEnumerable<Incident>>? earlier = null)
{
    private static readonly TimeSpan Fine = TimeSpan.FromMinutes(5), FineFor = TimeSpan.FromHours(2), KeepFor = TimeSpan.FromDays(31);

    private sealed record Slot(DateTimeOffset At, TokenCount Use);

    private sealed record Kept(DateTimeOffset Since, TokenCount Total, List<Slot> Slots);

    private readonly Lock _lock = new();
    private Kept? _kept;

    // Only when it is needed, because the incidents may not be read yet.
    private Kept Current => _kept ??= OwnFile.Read<Kept>(path) ?? Begin();

    private Kept Begin()
    {
        var old = (earlier?.Invoke() ?? []).Where(i => i.Tokens is not null).Select(i => new Slot(i.OpenedAt, i.Tokens!)).ToList();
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

    private static TokenCount Sum(IEnumerable<Slot> slots) => slots.Aggregate(new TokenCount(), (sum, s) => sum.Add(s.Use));

    public void Add(TokenCount use)
    {
        lock (_lock)
        {
            var kept = Current;
            _kept = Tidy(kept with { Total = kept.Total.Add(use), Slots = [.. kept.Slots, new Slot(clock.GetUtcNow(), use)] });
            OwnFile.Write(path, _kept);
        }
    }

    public TokenTotals Totals
    {
        get
        {
            Kept kept;
            lock (_lock) kept = Current;
            var now = clock.GetUtcNow();
            var local = TimeZoneInfo.ConvertTime(now, clock.LocalTimeZone);
            TokenCount After(DateTimeOffset start) => Sum(kept.Slots.Where(s => s.At >= start));
            return new TokenTotals(After(now.AddHours(-1)), After(now - local.TimeOfDay), After(now.AddDays(-7)), After(now.AddDays(-30)), kept.Total, kept.Since);
        }
    }
}
