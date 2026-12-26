using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Guardkeep.Fleet;

/// <summary>
/// Lets the PCs that an administrator added reach the dashboard of this Guardkeep, and nothing else. The dashboard still asks for its token.
/// </summary>
public sealed class DeviceGate(Settings settings, ILogger<DeviceGate> logger) : ICallee
{
    private const int MaxConnections = 100;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = [];
    private int _open;

    public bool Expects(string id) => settings.Devices.Any(d => d.Id == id);

    public async Task AnswerAsync(Link link, CancellationToken cancellation)
    {
        // A browser opens connections all the time.
        var now = DateTimeOffset.UtcNow;
        if (now - _seen.GetValueOrDefault(link.PeerId) > TimeSpan.FromHours(1)) logger.LogInformation("The PC {Device} opens the dashboard", settings.Devices.First(d => d.Id == link.PeerId).Name);
        _seen[link.PeerId] = now;

        try
        {
            if (Interlocked.Increment(ref _open) > MaxConnections) return;
            using var dashboard = new TcpClient { NoDelay = true };
            var (host, port) = Address(settings.Dashboard.Url);
            await dashboard.ConnectAsync(host, port, cancellation);
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var (near, far) = (dashboard.GetStream(), link.Stream);
            var asked = far.CopyToAsync(near, ended.Token);
            var answered = near.CopyToAsync(far, ended.Token);
            // Either side may close. What has been read is passed on by then.
            await await Task.WhenAny(asked, answered);
            await ended.CancelAsync();
        }
        catch (SocketException e)
        {
            logger.LogWarning("The dashboard does not answer: {Error}", e.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    internal static (string Host, int Port) Address(string url)
    {
        // An address that means "all of this machine" can be listened on, but not called.
        var uri = new Uri(url);
        var host = uri.Host.Trim('[', ']');
        return (IPAddress.TryParse(host, out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) ? "127.0.0.1" : host, uri.Port);
    }
}
