using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Guardkeep.Actions;
using Guardkeep.Metrics;

namespace Guardkeep.Fleet;

public sealed class NotPublicException() : NotCheckedException("Its address is not public.");

/// <summary>
/// The way to public addresses only. The servers of a hub say which websites they have, and one that was taken over must not be able to
/// send the hub to a router or another device in the network of the hub.
/// </summary>
public static class OutsideNetwork
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // Known for being up. One answer is enough.
    private static readonly string[] WellKnown = ["one.one.one.one", "dns.google"];

    private static readonly NeverBlock NotPublic = new([]);
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    // Addresses that contain an IPv4 address, which could be a private one.
    private static readonly IPNetwork[] TunnelsV6 = [IPNetwork.Parse("2001::/32"), IPNetwork.Parse("2002::/16")];

    /// <summary>Every request makes a new connection, as a new visitor does.</summary>
    public static HttpClient CreateClient() => new(CreateHandler(redirects: 5))
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "guardkeep-monitor" } },
    };

    public static SocketsHttpHandler CreateHandler(int redirects) =>
        new() { PooledConnectionLifetime = TimeSpan.Zero, UseProxy = false, UseCookies = false, AllowAutoRedirect = redirects > 0, MaxAutomaticRedirections = Math.Max(1, redirects), ConnectCallback = ConnectAsync };

    /// <summary>Whether this machine has internet access and can find names.</summary>
    public static async Task<bool> IsOnlineAsync(CancellationToken cancellation)
    {
        var tries = WellKnown.Select(async name =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(Patience);
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(name, 443, limit.Token);
                return true;
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException)
            {
                return false;
            }
        });
        return (await Task.WhenAll(tries)).Contains(true);
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (NotPublic.Contains(address)) return false;
        return address.AddressFamily == AddressFamily.InterNetwork
            || (GlobalV6.Contains(address) && !TunnelsV6.Any(t => t.Contains(address)) && !IsNeighbour(address));
    }

    /// <summary>With IPv6, the devices at home have public addresses too. They share at least the first 48 bits.</summary>
    private static bool IsNeighbour(IPAddress address) => NetworkInterface.GetAllNetworkInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .Any(own => own.AddressFamily == AddressFamily.InterNetworkV6 && own.GetAddressBytes().AsSpan(0, 6).SequenceEqual(address.GetAddressBytes().AsSpan(0, 6)));

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellation)
    {
        // It connects to the addresses that were checked, not to the name, which could have another address a moment later.
        var addresses = (await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellation)).Where(IsPublic).ToArray();
        if (addresses.Length == 0) throw new NotPublicException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellation);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
