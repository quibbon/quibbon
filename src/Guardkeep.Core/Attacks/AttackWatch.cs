using Guardkeep.Actions;
using Guardkeep.Platform;
using Guardkeep.Probes;

namespace Guardkeep.Attacks;

public interface IAttackReader
{
    /// <summary>The attacks that the logs show now.</summary>
    /// <exception cref="ProcessFailedException">The logs cannot be read.</exception>
    Task<IReadOnlyList<Attack>> ReadAsync(CancellationToken cancellation);
}

/// <summary>Reads the logs. It needs the rights for them, so it runs in the helper.</summary>
public sealed class AttackReader(Settings settings, IProcessRunner runner, LogReader logs, BlockList blocks, NeverBlock neverBlock, TimeProvider clock) : IAttackReader
{
    private const int MaxAttacks = 20;

    public async Task<IReadOnlyList<Attack>> ReadAsync(CancellationToken cancellation)
    {
        if (!settings.Attacks.Enabled) return [];
        var requests = new List<Request>();
        try
        {
            foreach (var name in settings.Attacks.Logs)
            {
                var path = settings.Diagnostics.Logs.First(l => l.Name == name).Path;
                // Containers keep the time in UTC, unless somebody changed that.
                var zone = ServiceNames.IsContainer(path) ? TimeZoneInfo.Utc : TimeZoneInfo.Local;
                requests.AddRange((await logs.ReadAsync(path, cancellation)).Select(l => WebLog.Read(l, zone)).OfType<Request>());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ProcessFailedException(e.Message);
        }

        var isProtected = neverBlock.For();
        var blocked = blocks.Active.Select(b => BlockList.NetworkOf(b.Address)).ToList();
        var attacks = AttackRules.Find(await FailedLoginsProbe.ReadAsync(runner, cancellation), requests, settings.Attacks, a => blocked.Exists(b => b.Contains(a)) || isProtected(a), clock.GetUtcNow());
        return attacks.Take(MaxAttacks).ToList();
    }
}

/// <summary>Reads once a minute in the background, because the logs can take longer than the other measurements.</summary>
public sealed class AttackWatch(IAttackReader reader, TimeProvider clock)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private Task<IReadOnlyList<Attack>>? _reading;
    private DateTimeOffset _started = DateTimeOffset.MinValue;

    /// <summary>Why the last reading failed.</summary>
    public string? Problem { get; private set; }

    /// <summary>The attacks at the last reading. Null: not known.</summary>
    public IReadOnlyList<Attack>? Current { get; private set; }

    public async Task<IReadOnlyList<Attack>?> LookAsync(CancellationToken cancellation)
    {
        if (_reading is null && clock.GetUtcNow() - _started >= Interval) (_reading, _started) = (reader.ReadAsync(cancellation), clock.GetUtcNow());
        if (_reading is not { IsCompleted: true } done) return Current;

        _reading = null;
        try
        {
            (Current, Problem) = (await done, null);
        }
        catch (ProcessFailedException e)
        {
            (Current, Problem) = (null, e.Message);
        }

        return Current;
    }
}
