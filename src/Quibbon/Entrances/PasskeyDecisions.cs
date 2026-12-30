using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Entrances;

/// <summary>What the page showed of a proposal.</summary>
internal sealed record ShownFix(string? Preview, string? Estimate, string? Reason);

/// <summary>
/// Approving and declining proposals with a passkey, the same for phones and for the people of clients. First comes a question for one decision, then the
/// answer with the signature. The signature is good for one person, server, problem, proposal, choice and text, once and for two minutes. Who may decide
/// on what is asked before the question, and again after the signature.
/// </summary>
internal abstract class PasskeyDecisions
{
    private const string Path = "/incidents/{id}/proposals/{proposal}";

    private sealed record Wanted(string? Kind, ShownFix? Shown);

    private sealed record Signed(string? Ticket, string? Credential, ShownFix? Shown);

    /// <summary>One decision of one person.</summary>
    internal sealed record Decision(string Server, string Incident, Proposal Proposal, bool IsApproval)
    {
        public ServerRequest RequestBy(string name) => new(IsApproval ? ServerOperation.Approve : ServerOperation.Decline, Incident) { Proposal = Proposal.Id, By = name };
    }

    /// <summary>The person and this sign-in of theirs, for the purpose of the signature.</summary>
    protected abstract IReadOnlyList<string> Who(HttpContext context);

    protected abstract Task<PasskeyQuestion> AskAsync(string purpose, HttpContext context);

    /// <summary>Whether the person who is signed in signed this now.</summary>
    protected abstract Task<bool> IsSignedAsync(string purpose, string ticket, string credential, HttpContext context);

    /// <returns>Why this person decides nothing on this server now, whatever it is, or null.</returns>
    protected virtual IResult? Refuse(HttpContext context, string server) => null;

    /// <returns>Why this person does not decide on this proposal now, or null.</returns>
    protected abstract IResult? Refuse(HttpContext context, Decision decision);

    protected abstract Task<ServerResponse> RunAsync(HttpContext context, IServer target, Decision decision, CancellationToken cancellation);

    /// <param name="open">Says for whom a route is.</param>
    public void Map(RouteGroupBuilder server, Action<RouteHandlerBuilder> open)
    {
        open(server.MapPost(Path + "/confirm", async Task<IResult> (string server, string id, string proposal, Wanted wanted, HttpContext context, IServiceProvider services) =>
        {
            // Who decides nothing here learns nothing else either.
            if (Refuse(context, server) is { } closed) return closed;
            if (wanted.Kind is not ("approve" or "decline")) return TypedResults.BadRequest();
            var (refusal, _, decision) = await LookAsync(services, context, server, id, proposal, wanted.Kind == "approve", wanted.Shown);
            return refusal ?? TypedResults.Ok(await AskAsync(PurposeOf(decision!, context), context));
        }));
        foreach (var kind in new[] { "approve", "decline" })
            open(server.MapPost($"{Path}/{kind}", async Task<IResult> (string server, string id, string proposal, Signed answer, HttpContext context, IServiceProvider services, IHostApplicationLifetime lifetime) =>
            {
                var (refusal, target, decision) = await LookAsync(services, context, server, id, proposal, kind == "approve", answer.Shown);
                if (refusal is not null) return refusal;
                if (!await IsSignedAsync(PurposeOf(decision!, context), answer.Ticket ?? "", answer.Credential ?? "", context)) return Problem("Your passkey did not confirm this, or it took too long. Try again.", 403);
                // The server took its time to answer, and a right or a server can be gone since.
                if ((Refuse(context, server) ?? Refuse(context, decision!)) is { } late) return late;
                if (Reach.Find(services, context.User, server) != target) return NoServer();
                // Not tied to the request: closing the browser must not interrupt an action halfway.
                var response = await RunAsync(context, target!, decision!, lifetime.ApplicationStopping);
                return response is { Status: StatusCodes.Status409Conflict, Json: "", Message: "" } ? Problem(Decided, 409) : Dashboard.Answer(response);
            }));
    }

    private const string Decided = "Somebody else decided this already, so nothing more was done.";

    private static IResult NoServer() => Problem("There is no such server for you.", 404);

    /// <summary>The proposal as the server has it now, if this person may decide on it and has seen all of it.</summary>
    private async Task<(IResult? Refusal, IServer? Target, Decision? Decision)> LookAsync(IServiceProvider services, HttpContext context, string server, string id, string proposal, bool isApproval, ShownFix? shown)
    {
        if (Refuse(context, server) is { } closed) return (closed, null, null);
        if (Reach.WhyNot(services, context.User, server, ServerOperation.Approve) is { } reason) return (Problem(reason, 403), null, null);
        if (Reach.Find(services, context.User, server) is not { } target) return (NoServer(), null, null);
        var response = await target.CallAsync(new ServerRequest(ServerOperation.Incident, id), context.RequestAborted);
        if (response.Status is not (StatusCodes.Status200OK or StatusCodes.Status404NotFound)) return (Dashboard.Answer(response), null, null);
        if (Read(response)?.Proposals.FirstOrDefault(p => p.Id == proposal) is not { } found) return (Problem("This is not waiting any more, so nothing was done.", 409), null, null);
        if (found.State != ProposalState.Pending) return (Problem(found.State == ProposalState.Expired ? "This fix is not offered any more, so nothing was done." : Decided, 409), null, null);
        var decision = new Decision(server, id, found, isApproval);
        if (Refuse(context, decision) is { } refusal) return (refusal, null, null);
        return shown != new ShownFix(found.Preview, found.Estimate, found.Reason) ? (Problem("The proposed fix has changed, so nothing was done. Read it again.", 409), null, null) : (null, target, decision);
    }

    private static Incident? Read(ServerResponse response)
    {
        try
        {
            return response.Status == StatusCodes.Status200OK ? response.Read<Incident>() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string PurposeOf(Decision decision, HttpContext context) =>
        JsonSerializer.Serialize<string[]>([decision.IsApproval ? "approve" : "decline", .. Who(context), decision.Server, decision.Incident, decision.Proposal.Id, HashOf(decision.Proposal)]);

    /// <summary>Of everything that the page shows, and of what the server would do.</summary>
    private static string HashOf(Proposal proposal) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize<string[]>(
        [proposal.Action, proposal.Preview, proposal.Estimate, proposal.Reason, .. proposal.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).SelectMany(a => new[] { a.Key, a.Value })]))));

    protected static IResult Problem(string message, int status) => TypedResults.Json(new { message }, IncidentStore.Json, statusCode: status);
}
