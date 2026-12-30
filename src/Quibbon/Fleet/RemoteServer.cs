using System.Collections.Concurrent;
using System.Text.Json;

namespace Quibbon.Fleet;

/// <summary>A server on the other end of its link, or not, when it is offline.</summary>
public sealed class RemoteServer : IServer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(75);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<ServerResponse>> _waiting = [];
    private readonly Lock _lock = new();
    private Link? _link;
    private long _lastId;
    private bool _removed;

    public bool IsConnected => _link is not null;

    /// <summary>Hears of each request before it leaves, and may take the answer. See <see cref="Hub.Calling"/>.</summary>
    public Func<ServerRequest, Func<ServerResponse, Task>?>? Calling { get; init; }

    /// <summary>Serves this server's connection until it ends. A newer one takes over, because the old one is probably dead.</summary>
    public async Task RunAsync(Link link, CancellationToken cancellation)
    {
        lock (_lock)
        {
            if (_removed) return;
            _link?.Dispose();
            FailWaiting();
            _link = link;
        }

        try
        {
            while (true)
            {
                var message = await link.ReceiveAsync(cancellation);
                if (message.Response is { } response && _waiting.TryRemove(message.Id, out var waiting)) waiting.TrySetResult(response.Checked());
            }
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException)
        {
            // Offline from here on. Whichever side calls does so again.
        }
        finally
        {
            lock (_lock)
                if (_link == link)
                {
                    _link = null;
                    FailWaiting();
                }
        }
    }

    /// <summary>Ends the connection for good.</summary>
    public void Remove()
    {
        lock (_lock)
        {
            _removed = true;
            _link?.Dispose();
        }
    }

    public async Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation)
    {
        if (Calling?.Invoke(request) is not { } answered) return await SendAsync(request, cancellation);
        var response = Lost;
        try
        {
            return response = await SendAsync(request, cancellation);
        }
        finally
        {
            // Also when nobody waits any more, because the server may have done it.
            await answered(response);
        }
    }

    private async Task<ServerResponse> SendAsync(ServerRequest request, CancellationToken cancellation)
    {
        var id = Interlocked.Increment(ref _lastId);
        var answer = new TaskCompletionSource<ServerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Link link;
        lock (_lock)
        {
            if (_link is null) return new ServerResponse(ServerResponse.NotConnected, Message: "The server is not connected.");
            link = _link;
            _waiting[id] = answer;
        }

        try
        {
            await link.SendAsync(new LinkMessage(id, Request: request), cancellation);
            // An action takes as long as it takes, and a broken connection ends the waiting anyway.
            return request.Operation is ServerOperation.Approve or ServerOperation.Execute or ServerOperation.BlockAttacker or ServerOperation.BlockRange ? await answer.Task.WaitAsync(cancellation) : await answer.Task.WaitAsync(Timeout, cancellation);
        }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
            return Lost;
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    private static ServerResponse Lost => new(ServerResponse.Lost, Message: "The server did not answer, or the connection broke.");

    private void FailWaiting()
    {
        foreach (var waiting in _waiting.Values) waiting.TrySetResult(Lost);
    }
}
