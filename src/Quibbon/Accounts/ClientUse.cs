using System.Globalization;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>What the LLM of the hub did for a client in one month.</summary>
/// <param name="Month">Such as <c>2027-01</c>, in UTC.</param>
/// <param name="Counted">In counted tokens, see <see cref="AiCounting"/>.</param>
/// <param name="Begun">The estimates for what is running now. It is part of <paramref name="Counted"/>.</param>
/// <param name="IsEstimated">Not every answer came with what it used.</param>
/// <param name="ResetsOn">The first day of the next month.</param>
public sealed record MonthOfUse(string Month, long Counted, long Begun, int Answers, bool IsEstimated, DateOnly ResetsOn)
{
    /// <returns>How much of an amount is used, from 0 to 100. Of nothing, everything is.</returns>
    public int PercentOf(long amount) => amount <= 0 ? 100 : (int)Math.Min(100, Counted * 100m / amount);
}

/// <summary>
/// Counts for each client what the LLM of the hub did for its servers, by calendar month in UTC. An estimate is written down before a question leaves, and
/// corrected after the answer. So questions at the same time cannot all slip through at the end, and a hub that stops halfway has counted what was running.
/// </summary>
public sealed class ClientUse
{
    private const int MonthsKept = 13;

    /// <param name="Running">The estimate for each question that has no answer yet.</param>
    private sealed record Kept(long Counted, int Answers, bool IsEstimated, Dictionary<string, long> Running);

    /// <summary>The place of one question in the count.</summary>
    public sealed record Place(string Client, string Month, string Id);

    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Dictionary<string, Kept>> _clients;

    public ClientUse(string path, TimeProvider clock)
    {
        (_path, _clock) = (path, clock);
        var wasThere = File.Exists(path);
        _clients = OwnFile.Read<Dictionary<string, Dictionary<string, Kept>>>(path) ?? [];
        IsLost = wasThere && !File.Exists(path);
        // Nobody will say any more what these used.
        foreach (var months in _clients.Values)
            foreach (var (month, kept) in months.ToList())
                if (kept.Running is not { Count: 0 }) months[month] = new Kept(kept.Counted + (kept.Running?.Values.Sum() ?? 0), kept.Answers + (kept.Running?.Count ?? 0), true, []);
    }

    /// <summary>The file could not be read and was put aside, so the counting began again.</summary>
    public bool IsLost { get; }

    public static string FileIn(string data) => Path.Combine(data, "client-use.json");

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    private static string MonthOf(DateOnly day) => day.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>The month of now, for <see cref="AiExtra"/>.</summary>
    public string Month => MonthOf(Today);

    public MonthOfUse Of(string client)
    {
        lock (_lock)
        {
            var today = Today;
            var kept = _clients.GetValueOrDefault(client)?.GetValueOrDefault(MonthOf(today)) ?? new Kept(0, 0, false, []);
            var running = kept.Running.Values.Sum();
            return new MonthOfUse(MonthOf(today), kept.Counted + running, running, kept.Answers, kept.IsEstimated, new DateOnly(today.Year, today.Month, 1).AddMonths(1));
        }
    }

    /// <summary>Takes a place for one question, before it leaves. When this fails, the question must not leave.</summary>
    /// <param name="estimate">In counted tokens.</param>
    /// <returns>Null when the amount of the client is used up.</returns>
    public Place? Take(Client client, long estimate)
    {
        lock (_lock)
        {
            var month = MonthOf(Today);
            if (!_clients.TryGetValue(client.Id, out var months)) months = [];
            var kept = months.GetValueOrDefault(month) ?? new Kept(0, 0, false, []);
            if (client.AmountIn(month) is { } amount && kept.Counted + kept.Running.Values.Sum() >= amount) return null;
            var place = new Place(client.Id, month, Guid.NewGuid().ToString("N"));
            kept.Running[place.Id] = estimate;
            months[month] = kept;
            foreach (var old in months.Keys.Order(StringComparer.Ordinal).SkipLast(MonthsKept).Where(m => m != month).ToList()) months.Remove(old);
            _clients[client.Id] = months;
            try
            {
                Save();
            }
            catch
            {
                kept.Running.Remove(place.Id);
                throw;
            }

            return place;
        }
    }

    /// <summary>Corrects the estimate. A question from the last evening of a month counts for that month.</summary>
    /// <param name="counted">Null: the model did nothing for it.</param>
    public void Settle(Place place, long? counted, bool isEstimated)
    {
        lock (_lock)
        {
            // The client may be gone.
            if (_clients.GetValueOrDefault(place.Client) is not { } months || months.GetValueOrDefault(place.Month) is not { } kept || !kept.Running.Remove(place.Id)) return;
            if (counted is { } sum) months[place.Month] = kept with { Counted = kept.Counted + sum, Answers = kept.Answers + 1, IsEstimated = kept.IsEstimated || isEstimated };
            Save();
        }
    }

    /// <summary>The client is gone.</summary>
    public void Forget(string client)
    {
        lock (_lock)
            if (_clients.Remove(client)) Save();
    }

    private void Save() => OwnFile.Write(_path, _clients, toDisk: true);
}
