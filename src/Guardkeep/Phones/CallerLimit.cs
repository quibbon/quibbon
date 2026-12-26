using System.Net;
using Guardkeep.Fleet;

namespace Guardkeep.Phones;

/// <summary>
/// Keeps one network from taking all connections of a port that is open to the internet, or from keeping the processor busy with new ones.
/// </summary>
internal sealed class CallerLimit(TimeProvider clock, int open = 30, int perMinute = 120)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private sealed class Caller
    {
        public int Open, Recent;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, Caller> _callers = [];
    private DateTimeOffset _started = clock.GetUtcNow();

    /// <summary>Runs <paramref name="serve"/> for the connection, or nothing if its network has too many.</summary>
    public async Task ServeAsync(IPAddress from, Func<Task> serve)
    {
        var network = LinkPort.Network(from);
        if (!Enter(network)) return;
        try
        {
            await serve();
        }
        finally
        {
            lock (_lock) _callers[network].Open--;
        }
    }

    private bool Enter(IPAddress network)
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            if (now - _started >= Window)
            {
                _started = now;
                foreach (var (address, old) in _callers.ToList())
                {
                    old.Recent = 0;
                    if (old.Open == 0) _callers.Remove(address);
                }
            }

            if (!_callers.TryGetValue(network, out var caller)) _callers[network] = caller = new Caller();
            if (caller.Open >= open || caller.Recent >= perMinute) return false;
            caller.Open++;
            caller.Recent++;
            return true;
        }
    }

    internal int Known
    {
        get
        {
            lock (_lock) return _callers.Count;
        }
    }
}
