using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Entrances;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Phones;

/// <summary>
/// The dashboard for phones, on an https address of its own. It has no token: a phone gets in with its passkey, after an administrator
/// added it. As far as the role of its account lets it, it can look, ask the AI, and approve or decline what the harness proposes, each with the passkey. Everything else that the
/// dashboard can do does not exist here.
/// </summary>
public sealed class PhoneApp(Settings settings, PhoneBook book, WebPush push, string dataPath, IServiceProvider main, TimeProvider clock, ILogger<PhoneApp> logger)
    : Entrance(settings, settings.Phone, new EntranceKind("quibbon-phone", "phones", "phone-keys", TimeSpan.FromDays(7)), dataPath, main, clock, logger)
{
    private const string PhoneId = "phone";

    private sealed record Code(string? Value);

    private sealed record Answered(string? Code, string? Ticket, string? Credential);

    private sealed record Confirm(string? Kind);

    private sealed record Test(string? Endpoint);

    private readonly PhoneKeys _keys = new(book, new Uri(settings.Phone.Url), clock);

    protected override string MorePolicy => "; manifest-src 'self'; worker-src 'self'";

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _keys.Dispose();
    }

    protected override bool Lets(IPAddress caller) => MayCall(caller, Settings.Phone);

    /// <summary>A phone that was removed is out, and the role is that of its account now, not when it signed in.</summary>
    protected override ClaimsPrincipal? Current(ClaimsPrincipal user) => user.FindFirstValue(PhoneId) is { } id && book.IsAdded(id) ? PrincipalOf(id) : null;

    protected override void Map(WebApplication app)
    {
        MapPage(app, "phone", "<link rel=\"manifest\" href=\"/manifest.json\"><meta name=\"theme-color\" content=\"#0b6b57\">");
        Dashboard.MapFile(app, "/worker.js", "worker.js", "text/javascript; charset=utf-8");
        app.MapGet("/manifest.json", () => TypedResults.Json(new
        {
            id = "/", name = Dashboard.Product, short_name = Dashboard.Product, start_url = "/", scope = "/", display = "standalone", background_color = "#0f1513", theme_color = "#0b6b57",
            icons = new[] { new { src = "/icon.svg", sizes = "any", type = "image/svg+xml", purpose = "any" } },
        }, contentType: "application/manifest+json"));

        if (Main.GetService<StatusPages>() is { } pages) StatusPages.Map(app, pages);
        MapSignIn(app.MapGroup("/api/phone").RequireRateLimiting(Strangers));
        var api = app.MapGroup("/api").RequireAuthorization().CheckRights();
        api.MapPost("/logout", async (HttpContext context) => await context.SignOutAsync()).Needs(Role.Viewer).ForClients();
        api.MapGet("/servers", (HttpContext context, IServiceProvider services) => Dashboard.ServersOf(services, Of(context).Name, context)).ForClients();
        var server = api.MapGroup("/servers/{server}");
        Dashboard.MapReading(server);
        MapDecisions(server);
        MapMessages(api);
    }

    /// <summary>Unless the settings say so, phones only get in from the network of the hub, also if somebody opens the port on the router, or the hub has
    /// a public IPv6 address.</summary>
    internal static bool MayCall(IPAddress caller, PhoneAccess phone) => phone.Public || !OutsideNetwork.IsPublic(caller);

    private Phone Of(HttpContext context) => book.Find(context.User.FindFirstValue(PhoneId)!)!;

    private void MapSignIn(RouteGroupBuilder api)
    {
        api.MapPost("/invited", async Task<IResult> (Code code, HttpContext context) =>
            book.Invited(code.Value ?? "") is { } phone ? TypedResults.Ok(await _keys.AskForNewAsync(phone, context)) : TypedResults.NotFound());
        api.MapPost("/add", async Task<IResult> (Answered answer, HttpContext context) =>
        {
            if (book.Invited(answer.Code ?? "") is not { } phone || !await _keys.AddAsync(phone, answer.Ticket ?? "", answer.Credential ?? "", context)) return TypedResults.NotFound();
            Logger.LogWarning("The phone {Phone} was added from {Address}", phone.Name, AddressOf(context));
            Tell("🟠", $"the phone {phone.Name} was added, from {AddressOf(context)}\n\nIf that was not you, run on that server: sudo quibbon remove-device {phone.Name}");
            return await SignInAsync(context, phone);
        });
        // With HttpContext alone, ASP.NET would take this for a handler that writes its answer itself.
        api.MapPost("/ask", async (HttpContext context, IServiceProvider _) => TypedResults.Ok(await _keys.AskAsync("sign in", null, context)));
        api.MapPost("/sign-in", async Task<IResult> (Answered answer, HttpContext context) =>
            await _keys.CheckAsync("sign in", answer.Ticket ?? "", answer.Credential ?? "", context) is { } phone ? await SignedInAsync(context, phone) : TypedResults.Unauthorized());
    }

    private Task<IResult> SignedInAsync(HttpContext context, Phone phone)
    {
        if (context.Connection.RemoteIpAddress is { } address && OutsideNetwork.IsPublic(address))
            Tell("🟢", $"the phone {phone.Name} signed in from the internet, from {AddressOf(context)}\n\nIf that was not you, run on that server: sudo quibbon remove-device {phone.Name}");
        return SignInAsync(context, phone);
    }

    private async Task<IResult> SignInAsync(HttpContext context, Phone phone)
    {
        if (PrincipalOf(phone.Id) is not { } user) return TypedResults.Unauthorized();
        await SignInAsync(context, user);
        Logger.LogInformation("The phone {Phone} signed in from {Address}", phone.Name, AddressOf(context));
        return TypedResults.NoContent();
    }

    /// <summary>The audit logs of the servers name who approved something.</summary>
    private ClaimsPrincipal? PrincipalOf(string id) => book.Look(id) is var (phone, role, by, account)
        ? PrincipalOf(by, role, [new Claim(PhoneId, phone.Id), .. account is null ? [] : Reach.ClaimsOf(account)]) : null;

    private void MapDecisions(RouteGroupBuilder server)
    {
        const string Path = "/incidents/{id}/proposals/{proposal}";
        // First the question, which is only good for this one proposal, then the answer with the signature.
        server.MapPost(Path + "/confirm", async Task<IResult> (string server, string id, string proposal, Confirm wanted, HttpContext context, IServiceProvider services) =>
        {
            if (wanted.Kind is not ("approve" or "decline")) return TypedResults.BadRequest();
            if (await ActionOfAsync(services, context.User, server, id, proposal, context.RequestAborted) is not { } action) return TypedResults.Conflict();
            return action == AnyCommandAction.ActionName && wanted.Kind == "approve" ? Forbidden()
                : TypedResults.Ok(await _keys.AskAsync(Purpose(wanted.Kind, server, id, proposal, context), Of(context), context));
        }).Needs(Role.Operator);
        MapDecision("approve", ServerOperation.Approve);
        MapDecision("decline", ServerOperation.Decline);

        void MapDecision(string kind, ServerOperation operation) => server.MapPost($"{Path}/{kind}", async Task<IResult> (string server, string id, string proposal, Answered answer, HttpContext context, IServiceProvider services, IHostApplicationLifetime lifetime) =>
        {
            if (Reach.Find(services, context.User, server) is not { } target) return TypedResults.NotFound();
            if (await _keys.CheckAsync(Purpose(kind, server, id, proposal, context), answer.Ticket ?? "", answer.Credential ?? "", context) is not { } phone || phone.Id != Of(context).Id) return TypedResults.Forbid();
            if (kind == "approve" && await ActionOfAsync(services, context.User, server, id, proposal, context.RequestAborted) is null or AnyCommandAction.ActionName) return Forbidden();
            return Dashboard.Answer(await target.CallAsync(new ServerRequest(operation, id) { Proposal = proposal, By = context.User.Identity!.Name! }, lifetime.ApplicationStopping));
        }).Needs(Rights.For(operation));
    }

    private static string Purpose(string kind, string server, string id, string proposal, HttpContext context) => JsonSerializer.Serialize(new[] { kind, server, id, proposal, context.User.FindFirstValue(PhoneId)! });

    private static IResult Forbidden() => TypedResults.Json(new { message = "A command that the AI wrote cannot be approved on a phone. Read it on a computer first." }, statusCode: StatusCodes.Status403Forbidden);

    /// <summary>The action of a proposal that waits, or null.</summary>
    private static async Task<string?> ActionOfAsync(IServiceProvider services, ClaimsPrincipal user, string server, string id, string proposal, CancellationToken cancellation) =>
        Reach.Find(services, user, server) is { } target ? await Dashboard.ActionOfAsync(target, id, proposal, cancellation) : null;

    private void MapMessages(RouteGroupBuilder api)
    {
        api.MapGet("/push", (HttpContext context) => TypedResults.Ok(new { push.PublicKey, On = book.Receivers.Any(r => r.Phone.Id == Of(context).Id) }));
        api.MapPost("/push", IResult (PushAddress address, HttpContext context) =>
        {
            if (address is not { Endpoint: not null, P256dh: not null, Auth: not null } || !WebPush.IsValid(address)) return TypedResults.BadRequest(new { message = "This browser uses a message service that Quibbon does not know." });
            book.SetPush(Of(context).Id, address);
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
        api.MapPost("/push/off", (HttpContext context, Test _) =>
        {
            book.SetPush(Of(context).Id, null);
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
        api.MapPost("/push/test", async Task<IResult> (HttpContext context, Test _) =>
        {
            if (book.Receivers.FirstOrDefault(r => r.Phone.Id == Of(context).Id) is not { Address: { } address }) return TypedResults.Conflict(new { message = "Messages are off." });
            try
            {
                var text = JsonSerializer.Serialize(new PhoneAlerts.PushText("This is a test", "Alerts arrive on this phone.", "/", "test"), IncidentStore.Json);
                return await push.SendAsync(address, text, true, context.RequestAborted) ? TypedResults.NoContent() : TypedResults.Conflict(new { message = "The phone takes no messages any more. Switch them off and on again." });
            }
            catch (IOException e)
            {
                return TypedResults.Conflict(new { message = $"The test was not sent. {e.Message}" });
            }
        }).Needs(Role.Viewer);
    }
}
