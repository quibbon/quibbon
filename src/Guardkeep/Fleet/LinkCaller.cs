using System.Net.Sockets;
using System.Text.Json;

namespace Guardkeep.Fleet;

/// <summary>Calls another Guardkeep and keeps the connection up.</summary>
public static class LinkCaller
{
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(1);

    /// <exception cref="IOException">It cannot be reached, or it is not the one with this id.</exception>
    public static async Task<Link> CallAsync(Peer peer, Identity me, bool test, CancellationToken cancellation)
    {
        var socket = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(Link.OpeningTime);
            await socket.ConnectAsync(peer.Host, peer.Port, limit.Token);
            return await Link.CallAsync(socket.GetStream(), me, peer.Id, test, limit.Token);
        }
        catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            socket.Dispose();
            throw new LinkException(e is SocketException ? $"{e.Message.TrimEnd('.')}." : "It does not answer. Is the port open in every firewall on the way?", e);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Calls until it is cancelled, again and again, with longer pauses while it does not work.</summary>
    /// <param name="serve">Uses the connection until it ends.</param>
    /// <param name="failed">Told why there is no connection.</param>
    public static async Task KeepCallingAsync(Peer peer, Identity me, Func<Link, Task> serve, Action<string> failed, CancellationToken cancellation)
    {
        var pause = TimeSpan.FromSeconds(1);
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var link = await CallAsync(peer, me, test: false, cancellation);
                pause = TimeSpan.FromSeconds(1);
                await serve(link);
                failed("The connection ended.");
            }
            catch (Exception e) when (e is IOException or JsonException or OperationCanceledException)
            {
                if (cancellation.IsCancellationRequested) return;
                failed(e.Message);
            }

            // A little chance keeps everybody from calling in the same moment after a break.
            await Task.Delay(pause * (1 + Random.Shared.NextDouble() / 2), cancellation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
        }
    }
}
