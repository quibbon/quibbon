using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Security;

namespace Quibbon.Watches;

/// <summary>Something that is wrong now.</summary>
/// <param name="Name">Tells it from the other findings of the same watch. Empty when there can only be one.</param>
/// <param name="Minutes">How long it must last before it counts as a problem.</param>
public sealed record Finding(string Name, string Title, string Details, double Minutes = 0)
{
    /// <summary>What it means and what to do, when there is nothing left to find out. Then the LLM is not asked.</summary>
    public Diagnosis? ByRules { get; init; }
}

/// <param name="Lines">What was measured, in words, also when all is fine.</param>
public sealed record WatchReading(IReadOnlyList<Finding> Findings, IReadOnlyList<string> Lines)
{
    public HardeningReport? Hardening { get; init; }
}

/// <summary>
/// Looks at one thing from time to time, such as a backup or a database. It must not change anything. The rules turn what it finds
/// into problems. To add one, write a kit, or implement this and register it.
/// </summary>
public interface IWatch
{
    /// <summary>Such as <c>backup:shop</c>. The problems it finds carry it in their key.</summary>
    string Id { get; }

    TimeSpan Every { get; }

    /// <exception cref="ProcessFailedException">It could not be read, which says nothing about the thing itself.</exception>
    Task<WatchReading> ReadAsync(CancellationToken cancellation);
}

/// <param name="Problem">Why it could not be read the last time, or null.</param>
public sealed record WatchResult(string Id, IReadOnlyList<Finding> Findings, IReadOnlyList<string> Lines, string? Problem = null)
{
    /// <summary>False until it was read for the first time, and while it cannot be read.</summary>
    public bool IsKnown { get; init; } = true;

    /// <summary>Only of the hardening test: all of it, also what is no problem.</summary>
    public HardeningReport? Hardening { get; init; }

    public const string KeyPrefix = "watch:";

    public string KeyOf(Finding finding) => finding.Name.Length == 0 ? KeyPrefix + Id : $"{KeyPrefix}{Id}:{finding.Name}";

    /// <summary>Whether a problem with this key came from here.</summary>
    public bool Owns(string key) => key == KeyPrefix + Id || key.StartsWith($"{KeyPrefix}{Id}:", StringComparison.Ordinal);
}

/// <param name="Stopped">Services that somebody stopped on purpose, through Quibbon.</param>
public sealed record WatchReport(IReadOnlyList<WatchResult> Results, IReadOnlyList<string> Stopped);

public interface IWatchSource
{
    /// <param name="wait">Wait until everything was read once, instead of returning what is known now.</param>
    /// <exception cref="ProcessFailedException">Nothing is known.</exception>
    Task<WatchReport> ReadAsync(bool wait, CancellationToken cancellation);
}

/// <summary>Runs each watch in the background when its time has come, so that a slow one never holds up the others.</summary>
public sealed class WatchBoard(IEnumerable<IWatch> watches, TimeProvider clock, Func<IReadOnlyList<string>>? stopped = null) : IWatchSource
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private sealed class Slot(IWatch watch)
    {
        public IWatch Watch => watch;

        /// <summary>It belongs to something that can be added and removed while Quibbon runs.</summary>
        public bool IsMoving { get; init; }
        public WatchResult Result { get; set; } = new(watch.Id, [], []) { IsKnown = false };
        public DateTimeOffset Due { get; set; } = DateTimeOffset.MinValue;
        public Task Running { get; set; } = Task.CompletedTask;

        /// <summary>Something changed while it was being read.</summary>
        public bool IsOutdated { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly List<Slot> _slots = watches.Select(w => new Slot(w)).ToList();

    public async Task<WatchReport> ReadAsync(bool wait, CancellationToken cancellation)
    {
        List<Task> running;
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            foreach (var slot in _slots.Where(s => s.Running.IsCompleted && s.Due <= now))
            {
                slot.Due = now + slot.Watch.Every;
                slot.IsOutdated = false;
                slot.Running = Task.Run(() => ReadAsync(slot), CancellationToken.None);
            }

            running = _slots.Select(s => s.Running).ToList();
        }

        if (wait) await Task.WhenAny(Task.WhenAll(running), Task.Delay(Patience, cancellation));
        lock (_lock) return new WatchReport(_slots.Select(s => s.Result).ToList(), stopped?.Invoke() ?? []);
    }

    /// <summary>Replaces the watches of what can be added and removed while Quibbon runs. The others go on as they are.</summary>
    public void Move(IEnumerable<IWatch> watches)
    {
        var slots = watches.Select(w => new Slot(w) { IsMoving = true }).ToList();
        lock (_lock)
        {
            _slots.RemoveAll(s => s.IsMoving);
            _slots.AddRange(slots);
        }
    }

    /// <summary>Has everything read again soon, because an action changed something. That is how Quibbon sees whether it helped.</summary>
    public void Refresh()
    {
        lock (_lock)
            foreach (var slot in _slots) (slot.Due, slot.IsOutdated) = (DateTimeOffset.MinValue, true);
    }

    private async Task ReadAsync(Slot slot)
    {
        WatchResult result;
        try
        {
            var reading = await slot.Watch.ReadAsync(CancellationToken.None);
            result = new WatchResult(slot.Watch.Id, reading.Findings, reading.Lines) { Hardening = reading.Hardening };
        }
        catch (Exception e)
        {
            // Whatever it was, the other watches go on.
            result = new WatchResult(slot.Watch.Id, [], [], Text.OneLine(e.Message, 300)) { IsKnown = false };
        }

        lock (_lock)
        {
            slot.Result = result;
            if (slot.IsOutdated) slot.Due = DateTimeOffset.MinValue;
            else if (!result.IsKnown && slot.Watch.Every > RetryAfter) slot.Due = clock.GetUtcNow() + RetryAfter;
        }
    }
}

/// <summary>What the service reads itself, together with what needs the rights of the helper.</summary>
public sealed class WatchSources(params IWatchSource[] all) : IWatchSource
{
    public async Task<WatchReport> ReadAsync(bool wait, CancellationToken cancellation)
    {
        var reports = await Task.WhenAll(all.Select(s => s.ReadAsync(wait, cancellation)));
        return new WatchReport(reports.SelectMany(r => r.Results).ToList(), reports.SelectMany(r => r.Stopped).ToList());
    }
}
