using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace Guardkeep.Fleet;

/// <summary>
/// Waits for calls on a port that may be open to the internet. Until a caller has proven a known key it gets little: a few seconds, one of
/// a few places, and nothing of what it sends is read outside of TLS.
/// </summary>
public sealed class LinkPort(int port, Identity me, Predicate<string> isKnown, Func<Link, CancellationToken, Task> serve, ILogger logger)
{
    private const int MaxOpening = 64;
    private const int MaxOpeningPerAddress = 4;
    private static readonly TimeSpan BetweenWarnings = TimeSpan.FromMinutes(10);

    /// <summary>Only for the tests on Windows, where the firewall asks the person at the screen about every program that others could call.
    /// It is no setting, because servers, PCs and phones could not connect then.</summary>
    internal static bool OnlyThisComputer { get; set; }

    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, int> _opening = [];
    private int _openingInAll;
    private int _refused;
    private DateTimeOffset _warned;

    public async Task RunAsync(CancellationToken cancellation)
    {
        var running = new HashSet<Task>();
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var listener = Listen();
                logger.LogInformation("Waiting for calls on port {Port}", port);
                while (true)
                {
                    Socket socket;
                    try
                    {
                        socket = await listener.AcceptSocketAsync(cancellation);
                    }
                    catch (SocketException)
                    {
                        // The caller is gone already, or there are too many open files. Both pass.
                        await Task.Delay(100, cancellation);
                        continue;
                    }

                    running.RemoveWhere(t => t.IsCompleted);
                    running.Add(AnswerAsync(socket, cancellation));
                }
            }
            catch (SocketException e)
            {
                // The rest of Guardkeep goes on without it.
                logger.LogError("Port {Port} cannot be used: {Error} Trying again in 30 seconds", port, e.Message);
                await Task.Delay(TimeSpan.FromSeconds(30), cancellation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await Task.WhenAll(running);
    }

    private TcpListener Listen()
    {
        var all = Socket.OSSupportsIPv6 && !OnlyThisComputer;
        var listener = new TcpListener(OnlyThisComputer ? IPAddress.Loopback : all ? IPAddress.IPv6Any : IPAddress.Any, port);
        if (all) listener.Server.DualMode = true;
        // On Windows another program could otherwise take the port over.
        if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
        try
        {
            listener.Start();
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private async Task AnswerAsync(Socket socket, CancellationToken cancellation)
    {
        // Away from the loop that accepts, whatever happens here.
        await Task.Yield();
        Link link;
        IPAddress? from = null;
        var counted = false;
        try
        {
            from = Network(((IPEndPoint)socket.RemoteEndPoint!).Address);
            counted = Enter(from);
            if (!counted)
            {
                socket.Dispose();
                return;
            }

            socket.NoDelay = true;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(Link.OpeningTime);
            link = await Link.AnswerAsync(new NetworkStream(socket, ownsSocket: true), me, isKnown, limit.Token);
        }
        catch (Exception e)
        {
            // A stranger can cause any error here, and none may reach further.
            socket.Dispose();
            if (!cancellation.IsCancellationRequested) Refused(from, e);
            return;
        }
        finally
        {
            if (counted) Leave(from!);
        }

        using (link)
        {
            if (link.IsTest) return;
            try
            {
                await serve(link, cancellation);
            }
            catch (Exception e) when (e is IOException or JsonException or OperationCanceledException)
            {
                // The connection ended. The other side calls again.
            }
        }
    }

    /// <summary>One caller usually has a whole /64 of IPv6 addresses.</summary>
    internal static IPAddress Network(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork) return address;
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }

    private bool Enter(IPAddress from)
    {
        lock (_lock)
        {
            var already = _opening.GetValueOrDefault(from);
            if (already >= MaxOpeningPerAddress || _openingInAll >= MaxOpening) return false;
            _opening[from] = already + 1;
            _openingInAll++;
            return true;
        }
    }

    private void Leave(IPAddress from)
    {
        lock (_lock)
        {
            if (--_opening[from] == 0) _opening.Remove(from);
            _openingInAll--;
        }
    }

    /// <summary>Scanners find every open port, so this must not fill the log.</summary>
    private void Refused(IPAddress? from, Exception error)
    {
        int refused;
        lock (_lock)
        {
            _refused++;
            if (DateTimeOffset.UtcNow - _warned < BetweenWarnings) return;
            (refused, _refused, _warned) = (_refused, 0, DateTimeOffset.UtcNow);
        }

        var expected = error is IOException or AuthenticationException or OperationCanceledException or SocketException or JsonException;
        logger.LogWarning(expected ? null : error, "Refused {Count} calls on port {Port} without a known key, the last one from {Address}", refused, port, from);
    }
}
