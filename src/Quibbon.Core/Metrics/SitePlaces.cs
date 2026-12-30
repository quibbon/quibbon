using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Quibbon.Actions;
using Quibbon.Attacks;

namespace Quibbon.Metrics;

/// <summary>
/// Whether a website is on this server at all. It looks now and then while all is well, so the answer is there when the website is down.
/// </summary>
/// <param name="look">The addresses of a name. Null: from DNS.</param>
/// <param name="own">The addresses of this server. Null: from its network interfaces.</param>
public sealed class SitePlaces(TimeProvider clock, Func<string, CancellationToken, Task<IPAddress[]>>? look = null, Func<IEnumerable<IPAddress>>? own = null)
{
    private static readonly TimeSpan Known = TimeSpan.FromHours(1), Unknown = TimeSpan.FromMinutes(5), Timeout = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, bool? IsElsewhere)> _found = new(StringComparer.OrdinalIgnoreCase);

    /// <returns>True: its name leads to another machine. Null: the addresses do not say it.</returns>
    public async Task<bool?> IsElsewhereAsync(string url, CancellationToken cancellation)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)) return null;
        var (now, host) = (clock.GetUtcNow(), address.IdnHost);
        if (_found.TryGetValue(host, out var last) && now - last.At < (last.IsElsewhere is null ? Unknown : Known)) return last.IsElsewhere;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Timeout);
        // When DNS does not answer now, what was so an hour ago is still the best that is known.
        var found = last.IsElsewhere;
        try
        {
            found = Judge(await (look ?? Dns.GetHostAddressesAsync)(host, limit.Token), [.. (own ?? NeverBlock.OwnAddresses)()]);
        }
        catch (Exception e) when (e is SocketException or ArgumentException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
        }

        _found[host] = (now, found);
        return found;
    }

    internal static bool? Judge(IReadOnlyCollection<IPAddress> site, IReadOnlyCollection<IPAddress> own)
    {
        var addresses = site.Select(Plain).ToList();
        var open = own.Select(Plain).Where(a => !NeverBlock.IsPrivate(a)).ToList();
        if (addresses.Exists(a => open.Exists(o => IsSame(a, o)))) return false;
        // A server behind a router does not know its public address, and Cloudflare stands in front of websites that may well be here.
        return addresses.Count > 0 && addresses.TrueForAll(a => !NeverBlock.IsPrivate(a) && !SharedAddresses.Contains(a) && open.Exists(o => o.AddressFamily == a.AddressFamily)) ? true : null;
    }

    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>With IPv6, a server has a whole network.</summary>
    private static bool IsSame(IPAddress a, IPAddress b) => a.Equals(b)
        || a.AddressFamily == AddressFamily.InterNetworkV6 && b.AddressFamily == AddressFamily.InterNetworkV6 && a.GetAddressBytes().AsSpan(0, 8).SequenceEqual(b.GetAddressBytes().AsSpan(0, 8));
}
