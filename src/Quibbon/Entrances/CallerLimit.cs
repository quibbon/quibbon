using System.Net;
using System.Net.Sockets;
using Quibbon.Fleet;

namespace Quibbon.Entrances;

/// <summary>
/// Keeps one network from taking all connections of a port that is open to the internet, or from keeping the processor busy with new ones.
/// </summary>
internal sealed class CallerLimit(TimeProvider clock, int open = 30, int perMinute = 120)
{
    /// <summary>With IPv6, one customer often has 65,536 networks of its own. All of them together get so many times what one gets.</summary>
    private const int ForAll = 4;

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
        var all = AllOf(network);
        if (!Enter(network, all)) return;
        try
        {
            await serve();
        }
        finally
        {
            lock (_lock)
            {
                _callers[network].Open--;
                if (all is not null) _callers[all].Open--;
            }
        }
    }

    /// <returns>The first address of its /48, or null for IPv4.</returns>
    private static IPAddress? AllOf(IPAddress network)
    {
        if (network.AddressFamily != AddressFamily.InterNetworkV6) return null;
        var bytes = network.GetAddressBytes();
        bytes.AsSpan(6).Clear();
        // Not the address of a network that is counted by itself.
        bytes[15] = 1;
        return new IPAddress(bytes);
    }

    private bool Enter(IPAddress network, IPAddress? all)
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

            var caller = Of(network);
            var together = all is null ? null : Of(all);
            if (caller.Open >= open || caller.Recent >= perMinute || together?.Open >= open * ForAll || together?.Recent >= perMinute * ForAll) return false;
            foreach (var one in new[] { caller, together }.OfType<Caller>())
            {
                one.Open++;
                one.Recent++;
            }

            return true;

            Caller Of(IPAddress address) => _callers.TryGetValue(address, out var known) ? known : _callers[address] = new Caller();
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
