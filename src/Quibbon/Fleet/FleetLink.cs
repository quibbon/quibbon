using System.Text.Json;
using Quibbon.Incidents;
using Quibbon.Owners;

namespace Quibbon.Fleet;

/// <summary>
/// Connects this server to its hub, by calling it or by waiting for its call, and answers what the hub asks, as far as
/// <c>fleet.access</c> allows it. All limits of the harness apply here, whatever the hub says.
/// </summary>
public sealed class FleetLink(FleetSettings settings, Identity me, LocalServer server, ILogger<FleetLink> logger, HubModel? hubModel = null, TimeProvider? clock = null, IOwners? owners = null) : BackgroundService, ICallee
{
    private const int MaxRequests = 16;

    private static readonly HashSet<ServerOperation> Viewing = [ServerOperation.Summary, ServerOperation.State, ServerOperation.Incident, ServerOperation.Incidents, ServerOperation.Check, ServerOperation.SearchMemory, ServerOperation.Timeline, ServerOperation.Trends, ServerOperation.Week, ServerOperation.AttackDay, ServerOperation.NextQuestion, ServerOperation.Answer];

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
        if (settings.NeedsOwner) return await HandleForOwnerAsync(request, cancellation);
        if (settings.Access != "manage" && !Viewing.Contains(request.Operation))
            return new ServerResponse(403, Message: "This server lets the hub look but not change anything (fleet.access).");
        if (server.RefusalForHub(request) is { } refusal) return new ServerResponse(403, Message: refusal);
        return await CallAsync(request, $"the hub ({Text.OneLine(request.By, 40)})", cancellation);
    }

    /// <summary>
    /// The hub only carries messages here. For what needs an owner, it first gets what would be done, in the words of this server, and brings the same
    /// request again with a signature. The text is made anew then, so the signature fits only when it would still do the same.
    /// </summary>
    private async Task<ServerResponse> HandleForOwnerAsync(ServerRequest request, CancellationToken cancellation)
    {
        try
        {
            var need = OwnerRequests.Of(request);
            if (need == Need.Refused || owners is null) return new ServerResponse(403, Message: "This server does not do this for a hub. Use its own dashboard.");
            if (server.RefusalForHub(request) is not null) return new ServerResponse(403, Message: "A command that is not one of the listed actions can only be approved on the server's own dashboard or in its own Telegram chat.");
            if (request.Operation == ServerOperation.People) return await AnswerPeopleAsync(request, cancellation);
            if (need != Need.Owner) return await CallAsync(request, $"the hub ({Text.OneLine(request.By, 40)})", cancellation);
            if (await server.DescribeAsync(request, cancellation) is not { } text) return ServerResponse.NotFound;

            var statement = new Statement(me.Id, Environment.MachineName, request.Number, OwnerRequests.SubjectOf(request), request.Operation == ServerOperation.Decline ? "decline" : "approve", text);
            if (request.Signature is not { } signature)
                return ServerResponse.Of(new ToSign(statement.Server, statement.Machine, await owners.AskAsync(cancellation), statement.Subject, statement.Choice, text, [.. (await owners.PeopleAsync(cancellation)).Keys.Where(o => o.MaySign(statement.Subject)).Select(o => o.Id)]))
                    with { Status = ServerResponse.NeedsSignature, Message = "An owner of this server has to sign this." };
            string owner;
            try
            {
                owner = await owners.CheckAsync(statement, signature, cancellation);
            }
            catch (RejectedException e)
            {
                logger.LogWarning("The hub sent {Operation} with a signature that does not count: {Problem}", request.Operation, e.Message);
                return new ServerResponse(403, Message: e.Message);
            }

            return await CallAsync(request, $"{owner}, with a passkey", cancellation);
        }
        catch (RejectedException e)
        {
            return ServerResponse.BadRequest with { Message = e.Message };
        }
        catch (Exception e) when (e is IOException or Platform.ProcessFailedException)
        {
            return new ServerResponse(500, Message: e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Failed(e);
        }
    }

    /// <summary>The side with the rights checks the list. This only passes it on.</summary>
    private async Task<ServerResponse> AnswerPeopleAsync(ServerRequest request, CancellationToken cancellation)
    {
        if (request.Text.Length == 0) return ServerResponse.Of(new PeopleAnswer((await owners!.PeopleAsync(cancellation)).Version));
        try
        {
            var version = await owners!.ChangePeopleAsync(JsonSerializer.Deserialize<SignedPeople>(request.Text, IncidentStore.Json) ?? throw new JsonException("It is empty."), cancellation);
            logger.LogInformation("List {Version} of the people who may sign counts from now on", version);
            return ServerResponse.Of(new PeopleAnswer(version));
        }
        catch (Exception e) when (e is RejectedException or JsonException)
        {
            logger.LogWarning("The hub sent a list of people that does not count: {Problem}", e.Message);
            return new ServerResponse(403, Message: e is RejectedException ? e.Message : "The list of people cannot be read.");
        }
    }

    private async Task<ServerResponse> CallAsync(ServerRequest request, string by, CancellationToken cancellation)
    {
        try
        {
            return await server.CallAsync(request with { By = by }, cancellation);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Failed(e);
        }
    }

    private ServerResponse Failed(Exception e)
    {
        logger.LogError(e, "A request of the hub failed");
        return new ServerResponse(500, Message: "Unexpected error. The log of the server has the details.");
    }
}
