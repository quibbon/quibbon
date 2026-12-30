using System.Text.Json;
using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Entrances;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Accounts;

/// <summary>What the people of clients decide, at their address only: the fixes in <see cref="ClientFixes"/>, on their own servers, if an administrator lets them.</summary>
/// <param name="find">The person who is signed in, as they are now. Null when the sign-in is over.</param>
internal sealed class ClientDecisions(ClientBook clients, ClientKeys keys, Hub? hub, Func<HttpContext, Account?> find, AuditLog? audit, Action<string, string> tell) : PasskeyDecisions
{
    private const string ForTeam = "The people who look after your servers decide this.";

    /// <summary>Whether this person may decide at all.</summary>
    public bool May(HttpContext context) => find(context) is { MayApprove: true, Client: { Length: > 0 } client } && clients.HasAccess(client);

    protected override IReadOnlyList<string> Who(HttpContext context) => find(context) is { } me ? [me.Id, me.Stamp] : [];

    protected override Task<PasskeyQuestion> AskAsync(string purpose, HttpContext context) => keys.AskAsync(purpose, find(context), context);

    protected override async Task<bool> IsSignedAsync(string purpose, string ticket, string credential, HttpContext context) =>
        await keys.CheckAsync(purpose, ticket, credential, context) is var (account, _) && account.Id == find(context)?.Id;

    protected override IResult? Refuse(HttpContext context, string server) => find(context) is not { } me ? TypedResults.Unauthorized()
        : !me.MayApprove ? Problem($"Your account may not decide on fixes, so nothing was done. {ForTeam}", 403)
        : !clients.HasAccess(me.Client) ? Problem("Your access has ended, so nothing was done.", 403) : null;

    protected override IResult? Refuse(HttpContext context, Decision decision) => ClientFixes.EffectOf(decision.Proposal) is null ? Problem(ForTeam, 403)
        : MemberOf(context, decision.Server) is { IsOnline: true, IsManaged: false } ? Problem($"This server cannot be changed from here. {ForTeam}", 403) : null;

    private Member? MemberOf(HttpContext context, string server) => find(context) is { } me ? hub?.FindOf(me.Client, server) : null;

    protected override async Task<ServerResponse> RunAsync(HttpContext context, IServer target, Decision decision, CancellationToken cancellation)
    {
        var me = find(context)!;
        var client = clients.Find(me.Client)?.Name ?? "";
        var proposal = decision.Proposal;
        void Record(string kind, string result) => audit?.Write(kind, new
            { me.Name, client, id = me.Client, server = decision.Server, incident = decision.Incident, proposal = proposal.Id, proposal.Action, proposal.Preview, decision = decision.IsApproval ? "approved" : "declined", result });
        // Before it, so that this is there whatever happens then.
        Record("client_decided", "");
        var response = await target.CallAsync(decision.RequestBy(me.Name) with { IsOfClient = true }, cancellation);
        var result = ResultOf(response, decision.IsApproval);
        Record("client_decision_ended", result);
        // Nothing came of it, and the person is told why.
        if (response.IsOk || response.Status == ServerResponse.Lost)
            tell(decision.IsApproval ? "🟠" : "🟡", $"{me.Name} of the client {client} {(decision.IsApproval ? "approved" : "declined")} this on {decision.Server}: {Text.OneLine(proposal.Preview, 400)}\n\n{result}");
        return response;
    }

    /// <summary>First what never changes, because a right that would not help is no news.</summary>
    private string? WhyNot(Proposal proposal, Account me, bool isManaged) =>
        ClientFixes.EffectOf(proposal) is null ? "The people who look after your servers decide on this kind of fix."
        : !me.MayApprove ? "Your account may only look. The people who look after your servers decide on this, or let you do it."
        : !clients.HasAccess(me.Client) ? "Your access has ended."
        : !isManaged ? "This server cannot be changed from here. The people who look after your servers decide on it there." : null;

    /// <summary>For a server that belongs to these people alone. It has its own list of whose signature counts.</summary>
    private string? WhyNotSigned(Proposal proposal, Account me) =>
        proposal.Action == AnyCommandAction.ActionName ? "The AI wrote this command, so it can only be approved on the server's own dashboard."
        : !me.MayApprove ? "Your account may only look." : !clients.HasAccess(me.Client) ? "Your access has ended." : null;

    private static string ResultOf(ServerResponse response, bool isApproval)
    {
        if (response.Status == ServerResponse.Lost) return "The server did not answer, so nobody knows yet whether it happened.";
        if (!response.IsOk) return $"Nothing was done. {response.Message}".TrimEnd();
        if (!isApproval) return "Nothing was done on the server.";
        try
        {
            var result = response.Read<ActionResult>();
            return $"{(result.Succeeded ? "It worked" : "It did not work")}: {Text.OneLine(result.Message, 400)}";
        }
        catch (JsonException)
        {
            return "The answer of the server could not be read.";
        }
    }

    /// <summary>Says of each proposal in an incident what it does, when this person may decide on it, and otherwise why not.</summary>
    public ServerResponse Mark(HttpContext context, string server, ServerResponse response)
    {
        if (response.Status != StatusCodes.Status200OK || find(context) is not { } me) return response;
        try
        {
            var member = MemberOf(context, server);
            var open = response.Read<Incident>().Proposals.Where(p => p.State == ProposalState.Pending).ToDictionary(p => p.Id, p => member is { NeedsOwner: true }
                ? (Effect: ClientFixes.EffectOf(p) ?? "Read all of it on the next page, where you sign it.", WhyNot: WhyNotSigned(p, me))
                : (Effect: ClientFixes.EffectOf(p), WhyNot: WhyNot(p, me, member is { IsManaged: true })));
            if (open.Count == 0 || JsonNode.Parse(response.Json) is not JsonObject incident) return response;
            foreach (var proposal in incident["proposals"]!.AsArray())
                if (open.TryGetValue((string)proposal!["id"]!, out var it)) proposal[it.WhyNot is null ? "effect" : "whyNot"] = it.WhyNot ?? it.Effect;
            return response with { Json = incident.ToJsonString(IncidentStore.Json) };
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            // Then it shows no buttons.
            return response;
        }
    }
}
