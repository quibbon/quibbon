using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Owners;

namespace Quibbon.Accounts;

/// <summary>
/// What the people of a client want from a server of theirs with <c>fleet.access</c> <c>owner</c>, at their address only. The hub passes it on. What needs a signature
/// comes back from the server as a <see cref="ToSign"/>, the page takes it to the approval page, and the same order comes again with the signature. The server
/// decides whether that is good. What is refused here only spares somebody the way.
/// </summary>
/// <param name="find">The person who is signed in, as they are now. Null when the sign-in is over.</param>
internal sealed class ClientOrders(ClientBook clients, Hub? hub, Func<HttpContext, Account?> find, AuditLog? audit)
{
    /// <param name="Number">Of the <see cref="ToSign"/> that was signed.</param>
    private sealed record Order(string? Text, string? Number, OwnerSignature? Signature);

    public bool IsOwner(HttpContext context) => find(context) is { IsOwner: true, MayApprove: true, Client: { Length: > 0 } client } && clients.HasAccess(client);

    /// <summary>The same routes as on the dashboard of the team, below another path, so that none of those is open by accident.</summary>
    /// <param name="open">Says for whom a route is.</param>
    public void Map(RouteGroupBuilder server, Action<RouteHandlerBuilder> open)
    {
        var signed = server.MapGroup("/signed");
        Dashboard.MapOrders((pattern, read) => open(signed.MapPost(pattern, async Task<IResult> (string server, Order order, HttpContext context, IHostApplicationLifetime lifetime) =>
        {
            if (find(context) is not { } me) return TypedResults.Unauthorized();
            if (!clients.HasAccess(me.Client)) return Problem("Your access has ended, so nothing was done.", 403);
            if (hub?.FindOf(me.Client, server) is not { } member) return Problem("There is no such server for you.", 403);
            if (!member.NeedsOwner) return Problem("The people who look after your servers do this.", 403);
            var request = read(name => Dashboard.FromRoute(context, name), order.Text ?? "") with { By = me.Name, IsOfClient = true, Number = order.Number ?? "", Signature = order.Signature };
            if (Refusal(request, me) is { } refusal) return Problem(refusal, 403);
            // Not tied to the request: closing the browser must not interrupt an action halfway.
            var response = await member.Server.CallAsync(request, lifetime.ApplicationStopping);
            if (request.Signature is not null) audit?.Write("client_order", new { me.Name, client = me.Client, server, operation = request.Operation.ToString(), about = request.Name, request.Proposal, response.Status });
            return Dashboard.Answer(Dashboard.WithoutTokens(response));
        })));
    }

    /// <returns>Why this person cannot ask for it, or null.</returns>
    internal static string? Refusal(ServerRequest request, Account me)
    {
        if (OwnerRequests.Of(request) == Need.Refused) return "This is only possible on the server's own dashboard.";
        return Rights.For(request.Operation) switch
        {
            Role.Viewer => null,
            Role.Operator => me.MayApprove ? null : "Your account may only look.",
            _ => me is { MayApprove: true, IsOwner: true } ? null : "Only an owner of this server may do this.",
        };
    }

    private static IResult Problem(string message, int status) => TypedResults.Json(new { message }, IncidentStore.Json, statusCode: status);
}
