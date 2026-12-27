namespace Guardkeep.Fleet;

/// <summary>
/// Connects this server to its hub, by calling it or by waiting for its call, and answers what the hub asks, as far as
/// <c>fleet.access</c> allows it. All limits of the harness apply here, whatever the hub says.
/// </summary>
public sealed class FleetLink(FleetSettings settings, Identity me, LocalServer server, ILogger<FleetLink> logger, HubModel? hubModel = null, TimeProvider? clock = null) : BackgroundService, ICallee
{
    private const int MaxRequests = 16;

    private static readonly HashSet<ServerOperation> Viewing = [ServerOperation.Summary, ServerOperation.State, ServerOperation.Incident, ServerOperation.Check, ServerOperation.SearchMemory, ServerOperation.Timeline, ServerOperation.Trends, ServerOperation.Week, ServerOperation.AttackDay, ServerOperation.NextQuestion, ServerOperation.Answer];

    private readonly SemaphoreSlim _free = new(MaxRequests, MaxRequests);
    private readonly HashSet<Task> _running = [];
    private Link? _current;
    private long _heard;

    /// <summary>When the hub last asked something, which it does every few seconds, or null. A connection can look alive long after the hub is gone.</summary>
    public DateTimeOffset? LastHeard => Interlocked.Read(ref _heard) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    public override void Dispose()
    {
        _free.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var hub = Peer.Parse(settings.Hub)!;
        if (hub.HasAddress)
            await LinkCaller.KeepCallingAsync(hub, me, link => AnswerAsync(link, stoppingToken), error => logger.LogWarning("No connection to the hub {Hub}: {Error}", hub.Address, error), stoppingToken);
        else
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // An action that is stopped halfway still puts back what it changed.
        await Task.WhenAll(_running);
    }

    public bool Expects(string id) => Peer.Parse(settings.Hub) is { HasAddress: false } hub && hub.Id == id;

    public async Task AnswerAsync(Link link, CancellationToken cancellation)
    {
        logger.LogInformation("Connected to the hub. It may {Access}.", settings.Access);
        // The hub calls again when it lost the connection, which may still look alive from here.
        Interlocked.Exchange(ref _current, link)?.Dispose();
        try
        {
            while (true)
            {
                var message = await link.ReceiveAsync(cancellation);
                if (message.Request is not { } request) continue;
                Interlocked.Exchange(ref _heard, (clock ?? TimeProvider.System).GetUtcNow().UtcTicks);
                await _free.WaitAsync(cancellation);
                lock (_running)
                {
                    _running.RemoveWhere(t => t.IsCompleted);
                    _running.Add(RespondAsync(message.Id, request));
                }
            }
        }
        finally
        {
            // Not when a newer connection took over.
            if (Interlocked.CompareExchange(ref _current, null, link) == link) hubModel?.Leave();
        }

        async Task RespondAsync(long id, ServerRequest request)
        {
            try
            {
                await link.SendAsync(new LinkMessage(id, Response: await HandleAsync(request, cancellation)), cancellation);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // The hub is gone, but an approved action still ran to its end. The incident and the audit log have the result.
            }
            finally
            {
                _free.Release();
            }
        }
    }

    internal async Task<ServerResponse> HandleAsync(ServerRequest request, CancellationToken cancellation)
    {
        if (settings.Access != "manage" && !Viewing.Contains(request.Operation))
            return new ServerResponse(403, Message: "This server lets the hub look but not change anything (fleet.access).");
        if (server.RefusalForHub(request) is { } refusal) return new ServerResponse(403, Message: refusal);
        try
        {
            return await server.CallAsync(request with { By = $"the hub ({Text.OneLine(request.By, 40)})" }, cancellation);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "A request of the hub failed");
            return new ServerResponse(500, Message: "Unexpected error. The log of the server has the details.");
        }
    }
}
