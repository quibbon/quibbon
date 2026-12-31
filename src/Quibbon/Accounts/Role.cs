using System.Security.Claims;
using System.Text.Json.Serialization;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Accounts;

/// <summary>What somebody may do, on every way in. Each role may also do what those before it may.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Role>))]
public enum Role
{
    /// <summary>Looks, and changes nothing.</summary>
    Viewer,

    /// <summary>Takes care of problems: asks the AI, and approves or declines what the harness proposes.</summary>
    Operator,

    /// <summary>Also decides what is watched and who gets in.</summary>
    Administrator,
}

/// <summary>What a route needs.</summary>
/// <param name="IsRecorded">Whether its use is written into the audit log. Without effect where looking is enough.</param>
public sealed record Needs(Role Role, bool IsRecorded = true);

/// <summary>The one place that decides who may do what. The browser hides buttons, but only this counts.</summary>
public static class Rights
{
    /// <returns>What a request to a server needs. Whatever is not named here is for administrators, so that something new is never open by accident.</returns>
    public static Role For(ServerOperation operation) => operation switch
    {
        ServerOperation.Summary or ServerOperation.State or ServerOperation.Incident or ServerOperation.Incidents or ServerOperation.Timeline or ServerOperation.Trends or ServerOperation.Week or ServerOperation.AttackDay or ServerOperation.SearchMemory => Role.Viewer,
        // A question costs money, and a hint leads the AI to what it proposes, so neither is only looking.
        ServerOperation.Ask or ServerOperation.Say or ServerOperation.AddNote or ServerOperation.Approve or ServerOperation.Decline or ServerOperation.Ignore or ServerOperation.Hide or ServerOperation.BlockAttacker or ServerOperation.BlockRange
            or ServerOperation.Unblock or ServerOperation.Undo or ServerOperation.RunAutomation or ServerOperation.TestBackup or ServerOperation.TestHardening => Role.Operator,
        _ => Role.Administrator,
    };

    /// <summary>A command that the AI wrote can do anything, also what only an administrator may.</summary>
    public static Role ForApproving(string action) => action == Actions.AnyCommandAction.ActionName ? Role.Administrator : Role.Operator;

    public static bool Covers(this Role role, Role needed) => Enum.IsDefined(role) && role >= needed;

    /// <returns>Null when nobody is signed in.</returns>
    public static Role? RoleOf(ClaimsPrincipal user) => Enum.TryParse<Role>(user.FindFirstValue(ClaimTypes.Role), out var role) && Enum.IsDefined(role) ? role : null;

    public static bool May(ClaimsPrincipal user, Role needed) => RoleOf(user) is { } role && role.Covers(needed);

    public static TBuilder Needs<TBuilder>(this TBuilder builder, Role role, bool isRecorded = true) where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new Needs(role, isRecorded));

    /// <summary>What this route needs. A route that changes something and does not say what it needs is for administrators.</summary>
    internal static Needs Of(Endpoint? endpoint, string method) => endpoint?.Metadata.GetMetadata<Needs>() ?? new Needs(HttpMethods.IsGet(method) ? Role.Viewer : Role.Administrator);

    /// <summary>Checks the role before every route of the group, and whether it is there for clients, and writes down who changed something.</summary>
    public static RouteGroupBuilder CheckRights(this RouteGroupBuilder group)
    {
        group.AddEndpointFilter(async (call, next) =>
        {
            var context = call.HttpContext;
            var needs = Of(context.GetEndpoint(), context.Request.Method);
            if (!May(context.User, needs.Role)) return Refuse(needs.Role);
            if (Reach.IsClient(context.User) && context.GetEndpoint()?.Metadata.GetMetadata<ForClients>() is null) return TypedResults.Json(new { Message = Reach.Refusal }, IncidentStore.Json, statusCode: StatusCodes.Status403Forbidden);
            if (needs is { Role: not Role.Viewer, IsRecorded: true }) context.RequestServices.GetService<AuditLog>()?.Write("request", new { by = context.User.Identity?.Name, path = context.Request.Path.Value });
            return await next(call);
        });
        return group;
    }

    public static IResult Refuse(Role needed) => TypedResults.Json(new { Message = Refusal(needed) }, IncidentStore.Json, statusCode: StatusCodes.Status403Forbidden);

    public static string Refusal(Role needed) => needed == Role.Administrator ? "Only an administrator may do this." : "Your account may look, but not change anything.";
}
