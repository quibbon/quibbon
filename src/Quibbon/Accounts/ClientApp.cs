using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Net.Codecrete.QrCodeGenerator;
using Quibbon.Entrances;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Phones;

namespace Quibbon.Accounts;

/// <summary>
/// The dashboard for the people of clients, on an https address of its own that is open to the internet. They sign in with a passkey and with nothing
/// else, so there is no password or token to guess. They only look, and only at the servers of their client. Those whom an administrator lets also decide on some fixes, each with the passkey. An owner also decides who else belongs to the client, and adds servers. The team, its phones and the token
/// cannot sign in here, so a sign-in that somebody stole never reaches more than that.
/// </summary>
public sealed partial class ClientApp(Settings settings, AccountBook book, ClientBook clients, string dataPath, ClientAlerts alerts, AiKeys aiKeys, IServiceProvider main, TimeProvider clock, ILogger<ClientApp> logger)
    : Entrance(settings, settings.ClientAccess, new EntranceKind("quibbon-clients", "clients", "client-keys", TimeSpan.FromHours(24)), dataPath, main, clock, logger)
{
    private const string PasskeyId = "passkey", SignIn = "sign in";
    private const string NoCode = "This link is not good any more. It works once and for three days. Ask for a new one.";
    private const string NoDeviceCode = "This code is not good any more. It works once and for ten minutes. Make a new one on the device where you are signed in.";

    private sealed record Code(string? Value);

    private sealed record Answered(string? Ticket, string? Credential);

    private sealed record Added(string? Code, string? Ticket, string? Credential, string? Name);

    /// <param name="Remove">The passkey to remove, or nothing to add one.</param>
    /// <param name="ByCode">Another device is to add one, with a code.</param>
    private sealed record Change(string? Remove, bool ByCode);

    private sealed record Switch(bool On);

    private sealed record KeyChange(bool Remove);

    private sealed record NewAiKey(string? Key, string? Ticket, string? Credential);

    private sealed record Browser(string? Endpoint);

    private sealed record NewBrowser(string? Endpoint, string? P256dh, string? Auth, string? Ticket, string? Credential);

    /// <summary>A request without anything to say.</summary>
    private sealed record Nothing;

    /// <summary>In an hour, by one person.</summary>
    internal const int MostChanges = 20;

    /// <summary>Around a QR code, so that cameras find it.</summary>
    private const int QuietEdge = 4;

    private readonly TimeProvider _clock = clock;
    private readonly Dictionary<string, Queue<DateTimeOffset>> _changes = [];
    private readonly ClientPeople _people = new(book, clients);
    private readonly ClientKeys _keys = new(book, new ClientPeople(book, clients), new Uri(settings.ClientAccess.Url), new Uri(settings.ClientAccess.ApprovalPage), clock);

    private ClientDecisions Decisions => field ??= new ClientDecisions(clients, _keys, Main.GetService<Hub>(), Now, Main.GetService<AuditLog>(), Tell);
    private ClientOrders Orders => field ??= new ClientOrders(clients, Main.GetService<Hub>(), Now, Main.GetService<AuditLog>());

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _keys.Dispose();
    }

    protected override bool Lets(IPAddress caller) => true;

    protected override string MorePolicy => InstallablePolicy;

    /// <summary>For <see cref="AccountPages.Me"/>.</summary>
    protected override void AddTo(IServiceCollection services)
    {
        services.AddSingleton(book).AddSingleton(aiKeys).AddSingleton(Decisions).AddSingleton(Orders);
        if (Lists is { } lists) services.AddSingleton(lists);
    }

    /// <summary>A sign-in ends with its account, with its client, with a new code, and with the passkey it began with.</summary>
    protected override ClaimsPrincipal? Current(ClaimsPrincipal user) => Look(user) is var (account, passkey) ? PrincipalOf(account, passkey) : null;

    private (Account Account, AccountPasskey Passkey)? Look(ClaimsPrincipal user) =>
        user.FindFirstValue(DashboardAuth.AccountId) is { } id && _people.Find(id) is { } account && account.Stamp == user.FindFirstValue(DashboardAuth.AccountStamp)
        && account.Passkeys.FirstOrDefault(p => p.Id == user.FindFirstValue(PasskeyId)) is { } passkey ? (account, passkey) : null;

    /// <summary>The person of a request as they are at this moment, which is later than when it began.</summary>
    private Account? Now(HttpContext context) => Look(context.User)?.Account;

    private static ClaimsPrincipal PrincipalOf(Account account, AccountPasskey passkey) => PrincipalOf(account.Name, AccountBook.RoleOfClients,
        [new Claim(DashboardAuth.AccountId, account.Id), new Claim(DashboardAuth.AccountStamp, account.Stamp), new Claim(PasskeyId, passkey.Id), .. Reach.ClaimsOf(account)]);

    protected override void Map(WebApplication app)
    {
        MapPage(app, "client", InstallableHead);
        MapInstallable(app);
        // For everybody, because it is also about how to get in. It needs no script and says nothing about this hub.
        Dashboard.MapFile(app, "/guide", "guide.html", "text/html; charset=utf-8");
        MapSignIn(app.MapGroup("/api/client").RequireRateLimiting(Strangers));
        var api = app.MapGroup("/api").RequireAuthorization().CheckRights();
        api.MapPost("/logout", async (HttpContext context, Nothing _) =>
        {
            await context.SignOutAsync();
            return TypedResults.NoContent();
        }).Needs(Role.Viewer).ForClients();
        api.MapGet("/servers", (HttpContext context, IServiceProvider services) => Dashboard.ServersOf(services, "", context)).ForClients();
        var server = api.MapGroup("/servers/{server}");
        Dashboard.MapReading(server);
        Decisions.Map(server, r => r.Needs(Role.Viewer).ForClients());
        Orders.Map(server, r => r.Needs(Role.Viewer).ForClients());
        MapPasskeys(api.MapGroup("/me/passkeys").ForClients());
        MapAlerts(api.MapGroup("/me/alerts").ForClients());
        MapAiKey(api.MapGroup("/me/ai-key").ForClients());
        MapTeam(api.MapGroup("/team").ForClients());
        api.MapGet("/me/log", (HttpContext context, long? before) => AccountPages.LogOf(context, before)).ForClients();
    }

    private void MapSignIn(RouteGroupBuilder api)
    {
        api.MapPost("/invited", async Task<IResult> (Code code, HttpContext context) =>
        {
            if (_people.Invited(code.Value ?? "") is not { } account) return Problem(NoCode, 404);
            var question = await _keys.AskForNewAsync(First(account), account.Id, account.Name, context);
            return Json(new { account.Name, question.Ticket, question.Options });
        });
        api.MapPost("/join", async Task<IResult> (Added wanted, HttpContext context) =>
        {
            // Whoever fails here can try again with the same link: only a passkey that is kept uses it up.
            if (_people.Invited(wanted.Code ?? "") is not { } account || await _keys.NewAsync(First(account), account.Id, wanted.Ticket ?? "", wanted.Credential ?? "", context) is not { } key
                || book.Join(wanted.Code ?? "", KeptPasskey.From(key), wanted.Name ?? "") is not var (joined, passkey)) return Problem(NoCode, 404);
            Record("passkey_added", joined, passkey, context);
            Tell("🟠", $"{joined.Name} of the client {ClientOf(joined)} added a first passkey and can sign in now, from {AddressOf(context)}. If that was not {joined.Name}, remove the account under People.");
            return await SignInAsync(context, joined, passkey);
        });
        // For another device of somebody who has a passkey. An invitation is no such code, and such a code is no invitation.
        api.MapPost("/device", async Task<IResult> (Code code, HttpContext context) =>
        {
            if (_people.OfDeviceCode(code.Value ?? "") is not { } account) return Problem(NoDeviceCode, 404);
            var question = await _keys.AskForNewAsync(ForDevice(account, code.Value!), account.Id, account.Name, context);
            return Json(new { account.Name, Client = ClientOf(account), question.Ticket, question.Options });
        });
        api.MapPost("/device/join", async Task<IResult> (Added wanted, HttpContext context) => await TryAsync(async () =>
        {
            if (_people.OfDeviceCode(wanted.Code ?? "") is not { } account || await _keys.NewAsync(ForDevice(account, wanted.Code!), account.Id, wanted.Ticket ?? "", wanted.Credential ?? "", context) is not { } key
                || book.JoinDevice(wanted.Code!, KeptPasskey.From(key), wanted.Name ?? "") is not var (joined, passkey)) return Problem(NoDeviceCode, 404);
            Record("passkey_added", joined, passkey, context);
            Tell("🟠", $"{joined.Name} of the client {ClientOf(joined)} added another device with a code, from {AddressOf(context)}. If that was not {joined.Name}, make a new code for the account under People, which ends all its passkeys.");
            book.SignedIn(joined.Id);
            return await SignInAsync(context, joined, passkey);
        }));
        // The question names nobody, so it does not tell who has an account. With HttpContext alone, ASP.NET would take this for a handler that writes its answer itself.
        api.MapPost("/ask", async (Nothing _, HttpContext context) => Json(await _keys.AskAsync(SignIn, null, context)));
        api.MapPost("/sign-in", async Task<IResult> (Answered answer, HttpContext context) =>
        {
            // One answer for a passkey that nobody knows, one that was removed, and a signature that is wrong.
            if (await _keys.CheckAsync(SignIn, answer.Ticket ?? "", answer.Credential ?? "", context) is not var (account, passkey)) return TypedResults.Unauthorized();
            book.SignedIn(account.Id);
            return await SignInAsync(context, account, passkey);
        });

        api.MapPost("/server", (NewcomerServer wanted, HttpContext context) => AddServer(wanted, context));

        // Bound to the code too, so that a question from before a new code is worth nothing.
        static string First(Account account) => $"join {account.Id} {account.Code}";
        static string ForDevice(Account account, string code) => $"device {account.Id} {code.Trim()}";
    }

    private async Task<IResult> SignInAsync(HttpContext context, Account account, AccountPasskey passkey)
    {
        await SignInAsync(context, PrincipalOf(account, passkey));
        Record("signed_in", account, passkey, context);
        Logger.LogInformation("{Name} of a client signed in from {Address}", account.Name, AddressOf(context));
        return TypedResults.NoContent();
    }

    /// <summary>The passkeys of the person who is signed in. A sign-in alone changes nothing: each change is signed with a passkey, and the question for it is good for this one change.</summary>
    private void MapPasskeys(RouteGroupBuilder api)
    {
        api.MapGet("", (HttpContext context) => Json(Of(context).Passkeys.Select(p => new { p.Id, p.Name, p.AddedAt, p.LastUsed, IsThis = p.Id == context.User.FindFirstValue(PasskeyId) })));
        // For the approval page, where the person sees the code of the passkey. They are public keys.
        api.MapGet("/keys", (HttpContext context) => Json(PeopleBook.LinesOf(Of(context)).Select(k => new { k.Id, Key = k.PublicKey })));
        api.MapPost("/ask", async Task<IResult> (Change wanted, HttpContext context) =>
        {
            var me = Of(context);
            if (wanted.Remove is { } id && me.Passkeys.All(p => p.Id != id)) return TypedResults.NotFound();
            return Json(await _keys.AskAsync(Purpose(wanted.Remove is not null ? "remove" : wanted.ByCode ? "device" : "confirm", me, wanted.Remove ?? ""), me, context));
        }).Needs(Role.Viewer);
        api.MapPost("/confirm", async Task<IResult> (Answered answer, HttpContext context) =>
        {
            var me = Of(context);
            if (!await IsMeAsync(Purpose("confirm", me), answer.Ticket, answer.Credential, me, context)) return Problem("That was not one of your passkeys.", 403);
            return Json(await _keys.AskForNewAsync(Purpose("add", me), me.Id, me.Name, context));
        }).Needs(Role.Viewer);
        api.MapPost("/add", async Task<IResult> (Added wanted, HttpContext context) => await TryAsync(async () =>
        {
            var me = Of(context);
            const string NotAdded = "The passkey was not added. Try again.";
            if (await _keys.NewAsync(Purpose("add", me), me.Id, wanted.Ticket ?? "", wanted.Credential ?? "", context) is not { } key) return Problem(NotAdded, 409);
            if (IsTooMuch(me)) return TooMuch;
            if (book.AddPasskey(me.Id, me.Stamp, KeptPasskey.From(key), wanted.Name ?? "") is not { } passkey) return Problem(NotAdded, 409);
            Record("passkey_added", me, passkey, context);
            Tell("🟠", $"{me.Name} of the client {ClientOf(me)} added another passkey, from {AddressOf(context)}. If that was not {me.Name}, make a new code for the account under People, which ends all its passkeys.");
            return TypedResults.NoContent();
        })).Needs(Role.Viewer);
        api.MapPost("/device", async Task<IResult> (Answered answer, HttpContext context) => await TryAsync(async () =>
        {
            var me = Of(context);
            if (await _keys.CheckAsync(Purpose("device", me), answer.Ticket ?? "", answer.Credential ?? "", context) is not var (account, passkey) || account.Id != me.Id) return Problem("That was not one of your passkeys.", 403);
            if (!clients.HasAccess(me.Client)) return Problem("The access has ended, so no device can be added.", 409);
            if (IsTooMuch(me)) return TooMuch;
            if (book.MakeDeviceCode(me.Id, me.Stamp, passkey.Id) is not var (kept, code)) return Problem("The code was not made. Try again.", 409);
            Main.GetService<AuditLog>()?.Write("device_code_made", new { me.Name, client = ClientOf(me), id = me.Client, passkey = passkey.Name, from = AddressOf(context) });
            Log(me, $"made a code for another device, with the passkey {passkey.Name}", context);
            // The browser keeps what is after # to itself, so the code is in no log on the way.
            var link = $"{Url.GetLeftPart(UriPartial.Authority)}/#device/{code}";
            var picture = QrCode.EncodeText(link, QrCode.Ecc.Medium);
            return Json(new { kept.Id, kept.Until, Link = link, Size = picture.Size + (2 * QuietEdge), Path = picture.ToGraphicsPath(QuietEdge) });
        })).Needs(Role.Viewer);
        api.MapGet("/device/{code}", (string code, HttpContext context) =>
        {
            var found = book.DeviceCodeOf(Of(context).Id, code);
            return Json(new { IsOpen = found?.IsOpen ?? false, Added = found?.Added is { } added ? new { added.Id, added.Name } : null });
        });
        // Ending one takes no passkey, because it only closes something.
        api.MapPost("/device/{code}/end", (string code, Nothing _, HttpContext context) =>
        {
            book.EndDeviceCode(Of(context).Id, code);
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
        api.MapPost("/{id}/remove", async Task<IResult> (string id, Answered answer, HttpContext context) => await TryAsync(async () =>
        {
            var me = Of(context);
            if (!await IsMeAsync(Purpose("remove", me, id), answer.Ticket, answer.Credential, me, context)) return Problem("That was not one of your passkeys.", 403);
            if (book.RemovePasskey(me.Id, id) is not { } passkey) return TypedResults.NotFound();
            Record("passkey_removed", me, passkey, context);
            return TypedResults.NoContent();
        })).Needs(Role.Viewer);
    }

    private static IResult TooMuch => Problem("You changed a lot in the last hour. Try again later.", StatusCodes.Status429TooManyRequests);

    /// <summary>Each of these changes is in the logs, and the team hears of most. Removing something and switching it off is always possible, because there is no more of that than of the others.</summary>
    /// <param name="what">Counted by itself, because it takes no passkey.</param>
    private bool IsTooMuch(Account me, string what = "")
    {
        var one = me.Id + what;
        lock (_changes)
        {
            var hourAgo = _clock.GetUtcNow().AddHours(-1);
            foreach (var (id, times) in _changes.ToList())
            {
                while (times.TryPeek(out var first) && first <= hourAgo) times.Dequeue();
                if (times.Count == 0) _changes.Remove(id);
            }

            var mine = _changes.TryGetValue(one, out var known) ? known : _changes[one] = [];
            if (mine.Count >= MostChanges) return true;
            mine.Enqueue(_clock.GetUtcNow());
            return false;
        }
    }

    /// <summary>What one signature is good for. It is worth nothing for any other change, account or time.</summary>
    /// <param name="what">The passkey or the browser it is about.</param>
    private static string Purpose(string kind, Account me, string what = "") => JsonSerializer.Serialize(new[] { kind, me.Id, me.Stamp, what });

    /// <summary>What the person who is signed in gets. There is no route to change it for somebody else, or to learn why a mail did not arrive.</summary>
    private void MapAlerts(RouteGroupBuilder api)
    {
        api.MapGet("", (HttpContext context) => Of(context) is var me ? Json(new { alerts.HasMail, me.Email, me.MailOn, Browsers = me.Passkeys.Sum(p => p.Devices.Count), PublicKey = alerts.PushKey }) : null);
        api.MapPost("/mail", IResult (Switch wanted, HttpContext context) =>
        {
            var me = Of(context);
            if (wanted.On == me.MailOn) return TypedResults.NoContent();
            if (wanted.On && IsTooMuch(me, " mail")) return TooMuch;
            if (wanted.On && !alerts.HasMail || book.SetMail(me.Id, wanted.On) is null) return Problem("There is no e-mail address for you, or this page sends no e-mail. Ask the people who run it.", 409);
            RecordAlerts(me, wanted.On ? "mail on" : "mail off", context);
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
        // The address of a browser is its secret, so only the browser itself asks for it.
        api.MapPost("/browser/is", (Browser asked, HttpContext context) => Json(new { On = Of(context).Passkeys.Any(p => p.Devices.Any(d => d.Address.Endpoint == asked.Endpoint)) })).Needs(Role.Viewer);
        // It lasts longer than the sign-in, so it takes a passkey, as adding a passkey does. The signature is for this one browser.
        api.MapPost("/browser/ask", async Task<IResult> (Browser asked, HttpContext context) => Of(context) is var me && asked.Endpoint is { Length: > 0 and <= 1000 } endpoint
            ? Json(await _keys.AskAsync(Purpose("browser", me, endpoint), me, context)) : TypedResults.BadRequest()).Needs(Role.Viewer);
        api.MapPost("/browser", async Task<IResult> (NewBrowser wanted, HttpContext context) => await TryAsync(async () =>
        {
            var address = new PushAddress(wanted.Endpoint ?? "", wanted.P256dh ?? "", wanted.Auth ?? "");
            if (!WebPush.IsValid(address)) return Problem("This browser uses a message service that Quibbon does not know.", 400);
            var me = Of(context);
            if (!await IsMeAsync(Purpose("browser", me, address.Endpoint), wanted.Ticket, wanted.Credential, me, context)) return Problem("That was not one of your passkeys.", 403);
            if (IsTooMuch(me)) return TooMuch;
            if (book.AddDevice(me.Id, me.Stamp, context.User.FindFirstValue(PasskeyId)!, address) is null) return TypedResults.Unauthorized();
            RecordAlerts(me, "browser on", context);
            return TypedResults.NoContent();
        })).Needs(Role.Viewer);
        api.MapPost("/browser/off", (Browser wanted, HttpContext context) =>
        {
            var me = Of(context);
            if (me.Passkeys.All(p => p.Devices.All(d => d.Address.Endpoint != wanted.Endpoint))) return TypedResults.NoContent();
            book.RemoveDevice(me.Id, wanted.Endpoint!);
            RecordAlerts(me, "browser off", context);
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
        api.MapPost("/test", async Task<IResult> (Nothing _, HttpContext context) => await TryAsync(async () =>
            await alerts.TestAsync(Of(context).Id, context.RequestAborted) is { } failed ? Problem(failed, 409) : TypedResults.NoContent())).Needs(Role.Viewer);
    }

    /// <summary>The only thing here that changes something for the whole client. Each time, a passkey signs for it. A key goes in and never comes out.</summary>
    private void MapAiKey(RouteGroupBuilder api)
    {
        const string Set = "ai key", Remove = "no ai key";
        api.MapPost("/ask", async Task<IResult> (KeyChange wanted, HttpContext context) => Of(context) is var me ? Json(await _keys.AskAsync(Purpose(wanted.Remove ? Remove : Set, me, me.Client), me, context)) : null!).Needs(Role.Viewer);
        api.MapPost("", async Task<IResult> (NewAiKey wanted, HttpContext context) => await TryAsync(async () =>
        {
            var me = Of(context);
            if (!await IsMeAsync(Purpose(Set, me, me.Client), wanted.Ticket, wanted.Credential, me, context)) return Problem("That was not one of your passkeys.", 403);
            if (!clients.HasAccess(me.Client)) return Problem("Your access has ended, so no key is needed.", 409);
            if (IsTooMuch(me)) return TooMuch;
            // Whoever was removed while Anthropic answered changes nothing any more.
            var key = await aiKeys.SetAsync(me.Client, wanted.Key ?? "", () => _people.Find(me.Id) is { } now && now.Stamp == me.Stamp && now.Client == me.Client, context.RequestAborted);
            Main.GetService<AuditLog>()?.Write("client_ai_key", new { id = me.Client, name = ClientOf(me), key.LastFour, by = me.Name, from = AddressOf(context) });
            Log(me, $"set an AI key, which ends with {key.LastFour}", context);
            Tell("🟠", $"{me.Name} of the client {ClientOf(me)} set an AI key, from {AddressOf(context)}. The servers of this client use it now, and not the AI of the hub.");
            return Json(key);
        })).Needs(Role.Viewer);
        api.MapPost("/remove", async Task<IResult> (Answered answer, HttpContext context) =>
        {
            var me = Of(context);
            if (!await IsMeAsync(Purpose(Remove, me, me.Client), answer.Ticket, answer.Credential, me, context)) return Problem("That was not one of your passkeys.", 403);
            if (!aiKeys.Remove(me.Client)) return TypedResults.NotFound();
            Main.GetService<AuditLog>()?.Write("client_ai_key_removed", new { id = me.Client, name = ClientOf(me), by = me.Name, from = AddressOf(context) });
            Log(me, "removed the AI key", context);
            Tell("🟠", $"{me.Name} of the client {ClientOf(me)} removed its AI key, from {AddressOf(context)}. The servers of this client use the AI of the hub again.");
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
    }

    /// <param name="what">Such as <c>mail on</c>.</param>
    private void RecordAlerts(Account me, string what, HttpContext context)
    {
        Main.GetService<AuditLog>()?.Write("client_alerts", new { me.Name, client = ClientOf(me), id = me.Client, what, from = AddressOf(context) });
        Log(me, $"switched alerts {(what.EndsWith("on", StringComparison.Ordinal) ? "on" : "off")}, {(what.StartsWith("mail", StringComparison.Ordinal) ? "by e-mail" : "in a browser")}", context);
    }

    private void Log(Account me, string what, HttpContext context) => Main.GetService<ClientLog>()?.Write(me.Client, me.Name, what, isTeam: false, detail: $"from {AddressOf(context)}");

    private async Task<bool> IsMeAsync(string purpose, string? ticket, string? credential, Account me, HttpContext context) =>
        await _keys.CheckAsync(purpose, ticket ?? "", credential ?? "", context) is var (account, _) && account.Id == me.Id;

    private Account Of(HttpContext context) => book.Find(context.User.FindFirstValue(DashboardAuth.AccountId)!)!;

    private string ClientOf(Account account) => clients.Find(account.Client)?.Name ?? "";

    private void Record(string kind, Account account, AccountPasskey passkey, HttpContext context)
    {
        Main.GetService<AuditLog>()?.Write(kind, new { account.Name, client = ClientOf(account), id = account.Client, passkey = passkey.Name, from = AddressOf(context) });
        Log(account, $"{(kind switch { "signed_in" => "signed in with", "passkey_added" => "added", _ => "removed" })} the passkey {passkey.Name}", context);
    }

    private static async Task<IResult> TryAsync(Func<Task<IResult>> change)
    {
        try
        {
            return await change();
        }
        catch (RejectedException e)
        {
            return Problem(e.Message, 400);
        }
    }

    private static IResult Problem(string message, int status) => TypedResults.Json(new { message }, IncidentStore.Json, statusCode: status);

    private static IResult Json<T>(T value) => TypedResults.Json(value, IncidentStore.Json);
}
