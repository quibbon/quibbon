using System.Globalization;
using System.Text.Json;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Owners;

namespace Quibbon.Accounts;

/// <summary>
/// What an owner decides for their own organisation: who belongs to it, and which servers. Here, the hub only keeps accounts and names. Whose passkey counts on a
/// server is in the list that an owner signs on the approval page, and the server checks it.
/// </summary>
public sealed partial class ClientApp
{
    private const string OnlyOwners = "Only an owner may do this.", NotYours = "That was not one of your passkeys.", NotThere = "This is not there any more.";
    private const string NoServerCode = "This command is not good any more. It works once and for an hour. Make a new one under \"Add a server\".";

    /// <summary>What is changed. The passkey signs all of it, so a signature for one change is worth nothing for another.</summary>
    /// <param name="What"><c>add</c>, <c>role</c>, <c>code</c> or <c>remove</c> for people, <c>server</c> to remove one, or <c>look</c> to let the team look.</param>
    /// <param name="About">The id of the person, the name of the server, or for how many days.</param>
    private sealed record TeamChange(string? What, string? About, string? Name, string? Role, string? Email, bool Mail, string? Ticket, string? Credential)
    {
        public string Signed => JsonSerializer.Serialize(new[] { What, About, Name, Role, Email, Mail ? "mail" : "" });
    }

    private sealed record SignedList(int Version, string? Number, OwnerSignature? Signature);

    /// <param name="Again">The server is there already. The command is run once more, for example with a new passkey.</param>
    private sealed record WantedServer(string? Name, bool Again);

    /// <param name="Owners">The ids of the passkeys that it trusts.</param>
    private sealed record NewcomerServer(string? Code, string? Id, IReadOnlyList<string?>? Owners);

    private PeopleBook? Lists => Main.GetService<PeopleBook>();
    private Hub? Servers => Main.GetService<Hub>();

    private Account? OwnerOf(HttpContext context) => Now(context) is { IsOwner: true, MayApprove: true } me && clients.HasAccess(me.Client) ? me : null;

    private static string RoleOf(Account account) => account.IsOwner ? "owner" : account.MayApprove ? "approve" : "look";

    private static string Describe(string role) => role switch { "owner" => "an owner", "approve" => "somebody who can approve", _ => "somebody who can look" };

    private void MapTeam(RouteGroupBuilder api)
    {
        api.MapGet("", IResult (HttpContext context) => OwnerOf(context) is { } me && Lists is { } lists ? Json(TeamOf(me, lists)) : Problem(OnlyOwners, 403));
        api.MapPost("/ask", async Task<IResult> (TeamChange wanted, HttpContext context) =>
            OwnerOf(context) is { } me ? Json(await _keys.AskAsync(Purpose("team", me, wanted.Signed), me, context)) : Problem(OnlyOwners, 403)).Needs(Role.Viewer);
        api.MapPost("", async Task<IResult> (TeamChange wanted, HttpContext context) => await TryAsync(async () =>
        {
            if (OwnerOf(context) is not { } me) return Problem(OnlyOwners, 403);
            if (!await IsMeAsync(Purpose("team", me, wanted.Signed), wanted.Ticket, wanted.Credential, me, context)) return Problem(NotYours, 403);
            // The passkey takes a while, and somebody may have changed this owner meanwhile.
            if (OwnerOf(context) is null) return Problem(OnlyOwners, 403);
            if (IsTooMuch(me, " team")) return TooMuch;
            return wanted.What switch
            {
                "add" => await AddPersonAsync(me, wanted, context),
                "role" => ChangeRole(me, wanted, context),
                "code" => await NewCodeAsync(me, wanted, context),
                "remove" => RemovePerson(me, wanted, context),
                "look" => LetTeamLook(me, wanted.About ?? "", context),
                "server" => RemoveServer(me, wanted.About ?? "", context),
                _ => TypedResults.BadRequest(),
            };
        })).Needs(Role.Viewer);
        // The signature is from the approval page. The servers check it once more, and they are the ones that count.
        api.MapPost("/list", async Task<IResult> (SignedList signed, HttpContext context) => await TryAsync(() =>
        {
            if (OwnerOf(context) is not { } me || Lists is not { } lists) return Task.FromResult(Problem(OnlyOwners, 403));
            if (signed is not { Number.Length: > 0 and <= 100, Signature: { } signature }) return Task.FromResult<IResult>(TypedResults.BadRequest());
            var list = lists.Sign(me, signed.Version, new PeopleSignature(signed.Number, signature));
            Main.GetService<AuditLog>()?.Write("client_people_signed", new { me.Name, id = me.Client, list.Version, list.Text, from = AddressOf(context) });
            Log(me, $"signed list {list.Version} of the people whose passkey counts", context);
            return Task.FromResult<IResult>(TypedResults.NoContent());
        })).Needs(Role.Viewer);
        // No passkey here, because it only makes a command, and the approval page asks for one before it shows that.
        api.MapPost("/servers", async Task<IResult> (WantedServer wanted, HttpContext context) => await TryAsync(() =>
        {
            if (OwnerOf(context) is not { } me || Lists is not { } lists || Servers is not { } hub || Main.GetService<ServerCodes>() is not { } codes) return Task.FromResult(Problem(OnlyOwners, 403));
            if (Main.GetService<HubSettings>() is not { AcceptCalls: true }) return Task.FromResult(Problem("Servers cannot call this page yet. Ask the people who run it.", 409));
            var name = (wanted.Name ?? "").Trim();
            var isThere = hub.FindOf(me.Client, name) is not null;
            if (wanted.Again && !isThere) return Task.FromResult(Problem(NotThere, 404));
            if (!wanted.Again && hub.WhyNotFor(clients.Find(me.Client)!, name) is { } problem) return Task.FromResult(Problem(problem, 409));
            if (lists.ToSign(me.Client) is not { } list) return Task.FromResult(Problem("Add a passkey first.", 409));
            if (IsTooMuch(me, " servers")) return Task.FromResult(TooMuch);
            var (kept, code) = codes.Make(me.Client, name, me.Name, wanted.Again);
            return Task.FromResult(Json(new { kept.Id, kept.Until, Code = code, List = ToSignFor(me, list) }));
        })).Needs(Role.Viewer);
        api.MapGet("/servers/{code}", IResult (string code, HttpContext context) => OwnerOf(context) is { } me
            ? Json(Main.GetService<ServerCodes>()?.Find(me.Client, code) is { } kept ? new { IsOpen = kept.Server.Length == 0, kept.Label, IsAdded = kept.Server.Length > 0 } : new { IsOpen = false, Label = "", IsAdded = false }) : Problem(OnlyOwners, 403));
    }

    /// <summary>What the approval page needs. It makes the text on the screen, and what is signed, from the list itself.</summary>
    private static object ToSignFor(Account me, PeopleList list) => new { list.Team, list.Version, list.Text, Me = me.Name, Keys = PeopleBook.LinesOf(me).Select(k => k.Id) };

    private object TeamOf(Account me, PeopleBook lists)
    {
        var (list, last, care) = (lists.ToSign(me.Client), lists.Latest(me.Client)?.List, Main.GetService<PeopleCare>());
        var known = last?.Read() ?? [];
        return new
        {
            People = book.Of(me.Client).Select(a => new
            {
                a.Id, a.Name, Role = RoleOf(a), Passkeys = a.Passkeys.Count, a.Email, a.AddedAt, a.LastSignIn, CodeUntil = a.Code.Length > 0 ? a.CodeUntil : (DateTimeOffset?)null, IsMe = a.Id == me.Id,
                // Not signed yet, so the servers do not know it.
                Waits = a.MayApprove && PeopleBook.LinesOf(a).Any(k => !known.Contains(k)),
            }),
            // Null when nobody has to sign anything.
            ToSign = list is not null && list != last ? ToSignFor(me, list) : null,
            // Only there while no list was ever signed: then nobody has to hurry.
            IsFirst = last is null,
            Servers = (Servers?.MembersOf(me.Client) ?? []).Select(m => new
            {
                Name = Servers!.LabelOf(m.Name), m.IsOnline, m.NeedsOwner, HasConnected = Servers.HasConnected(m.Name),
                // The server knows none of those who signed. Then only root there can help, with the command.
                IsBehind = m is { NeedsOwner: true, IsOnline: true } && last is not null && care?.VersionOn(m) is { } version && version < last.Version,
            }),
            HasMail = alerts.HasMail,
            // Null where the team looks after the servers anyway.
            Team = Servers is { IsForCustomers: true } ? new { LooksUntil = clients.LetsTeamLook(me.Client) ? clients.Find(me.Client)?.TeamLooksUntil : null } : null,
        };
    }

    private async Task<IResult> AddPersonAsync(Account me, TeamChange wanted, HttpContext context)
    {
        var (role, email) = (Checked(wanted.Role), (wanted.Email ?? "").Trim());
        if (wanted.Mail && (!alerts.HasMail || email.Length == 0)) return Problem("There is no e-mail address, or this page sends no e-mail.", 400);
        var (account, code) = book.Add(wanted.Name ?? "", AccountBook.RoleOfClients, me.Client, email);
        if (role != "look") account = book.SetMayApprove(account.Id, true, role == "owner") ?? account;
        RecordTeam(me, "account_added", account, $"added {account.Name}, as {Describe(role)}", context);
        return await HandOutAsync(me, account, code, wanted.Mail, true, context);
    }

    private IResult ChangeRole(Account me, TeamChange wanted, HttpContext context)
    {
        var role = Checked(wanted.Role);
        if (PersonOf(me, wanted.About) is not { } person) return Problem(NotThere, 404);
        if (person.Id == me.Id) return Problem("You cannot change your own role. Another owner can.", 409);
        if (book.SetMayApprove(person.Id, role != "look", role == "owner") is not { } account) return Problem(NotThere, 404);
        RecordTeam(me, "account_approve", account, $"made {account.Name} {Describe(role)}", context);
        return TypedResults.NoContent();
    }

    /// <summary>For somebody who has no passkey left.</summary>
    private async Task<IResult> NewCodeAsync(Account me, TeamChange wanted, HttpContext context)
    {
        if (PersonOf(me, wanted.About) is not { } person) return Problem(NotThere, 404);
        if (person.Id == me.Id) return Problem("You are signed in, so add a passkey under \"Your account\" instead.", 409);
        if (wanted.Mail && (!alerts.HasMail || person.Email.Length == 0)) return Problem("There is no e-mail address, or this page sends no e-mail.", 400);
        if (book.Invite(person.Id) is not var (account, code)) return Problem(NotThere, 404);
        RecordTeam(me, "account_code", account, $"made a new link for {account.Name}, whose old passkeys no longer work here", context);
        return await HandOutAsync(me, account, code, wanted.Mail, person is { Passkeys.Count: 0, LastSignIn: null }, context);
    }

    private IResult RemovePerson(Account me, TeamChange wanted, HttpContext context)
    {
        if (PersonOf(me, wanted.About) is not { } person) return Problem(NotThere, 404);
        // So there is always an owner, without counting them: the one who does this.
        if (person.Id == me.Id) return Problem("You cannot remove yourself. Another owner can.", 409);
        if (book.Remove(person.Id) is not { } account) return Problem(NotThere, 404);
        RecordTeam(me, "account_removed", account, $"removed {account.Name}", context);
        return TypedResults.NoContent();
    }

    /// <summary>Looking only. Nothing that the team does changes anything on these servers.</summary>
    private IResult LetTeamLook(Account me, string days, HttpContext context)
    {
        if (Servers is not { IsForCustomers: true } || !int.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || clients.LetTeamLook(me.Client, count) is not { } client) return TypedResults.BadRequest();
        var what = count == 0 ? "does not let the team look any more" : $"lets the team look into the servers for {count} day{(count == 1 ? "" : "s")}";
        Main.GetService<AuditLog>()?.Write("client_team_look", new { by = me.Name, id = me.Client, client.TeamLooksUntil, from = AddressOf(context) });
        Log(me, what, context);
        Tell("🟠", $"{me.Name} of the client {client.Name} {what}.");
        return TypedResults.NoContent();
    }

    /// <summary>The hub forgets it. On the server, everything goes on as it is.</summary>
    private IResult RemoveServer(Account me, string label, HttpContext context)
    {
        if (Servers?.FindOf(me.Client, label) is not { } member || !Servers.Remove(member.Name)) return Problem(NotThere, 404);
        Main.GetService<AuditLog>()?.Write("client_server_removed", new { by = me.Name, id = me.Client, server = member.Name, label, from = AddressOf(context) });
        Main.GetService<ClientLog>()?.Write(me.Client, me.Name, $"removed the server {label}", isTeam: false, label, $"from {AddressOf(context)}");
        Tell("🟠", $"{me.Name} of the client {ClientOf(me)} removed the server {label}.");
        return TypedResults.NoContent();
    }

    /// <summary>For the command on a server, which knows nothing but its code. It says the same about every code that is not good.</summary>
    private IResult AddServer(NewcomerServer wanted, HttpContext context)
    {
        if (Main.GetService<ServerCodes>() is not { } codes || Servers is not { } hub || wanted is not { Code.Length: 32, Id: { } id }) return Problem(NoServerCode, 404);
        var name = "";
        if (codes.Use(wanted.Code, id, Add) is not var (kept, problem, isNew)) return Problem(NoServerCode, 404);
        if (problem is not null) return Problem(problem, 409);
        if (!isNew) return Json(new { Name = kept.Label });
        Main.GetService<AuditLog>()?.Write("client_server_added", new { by = kept.By, id = kept.Client, server = name, label = kept.Label, key = id, from = AddressOf(context) });
        Main.GetService<ClientLog>()?.Write(kept.Client, kept.By, kept.IsAgain ? $"joined the server {kept.Label} again" : $"added the server {kept.Label}", isTeam: false, kept.Label, $"from {AddressOf(context)}");
        Tell("🟠", $"{kept.By} of the client {clients.Find(kept.Client)?.Name} {(kept.IsAgain ? "joined the server" : "added the server")} {kept.Label}{(kept.IsAgain ? " again" : "")}, from {AddressOf(context)}.");
        return Json(new { Name = kept.Label });

        string? Add(ServerCodes.Open open)
        {
            if (clients.Find(open.Client) is not { } client || !clients.HasAccess(client.Id)) return "The access has ended, so no server can be added.";
            // Somebody else could have put their code into a link to the approval page, and would see this server then.
            if (!book.Of(client.Id).Where(a => a.IsOwner).SelectMany(PeopleBook.LinesOf).Any(k => wanted.Owners?.Contains(k.Id) == true)) return "This command does not belong to an owner whom this server trusts. Make a new one under \"Add a server\".";
            if (open.IsAgain) return hub.FindOf(client.Id, open.Label)?.Peer?.Id == id ? null : $"This is not the server {open.Label}. Add it as a new one, or remove {open.Label} first if it was installed anew.";
            var (added, whyNot) = hub.AddFor(client, open.Label, id);
            name = added;
            return whyNot;
        }
    }

    /// <summary>By mail, nobody but the person gets the code. When it cannot be sent, the owner gets it.</summary>
    private async Task<IResult> HandOutAsync(Account me, Account account, string code, bool byMail, bool isNew, HttpContext context)
    {
        var problem = "";
        if (byMail)
        {
            try
            {
                await alerts.InviteAsync(account, code, isNew, CancellationToken.None);
                Log(me, $"sent {account.Name} the link by e-mail", context);
                return Json(new { account.Name, SentTo = account.Email, Until = account.CodeUntil });
            }
            catch (IOException)
            {
                // Why is for the people who run this, and says something about their mail server.
                problem = "The e-mail was not sent, so give the link to the person yourself.";
            }
        }

        return Json(new { account.Name, Link = $"{Url.GetLeftPart(UriPartial.Authority)}/#join/{code}", Until = account.CodeUntil, Problem = problem });
    }

    private Account? PersonOf(Account me, string? id) => book.Find(id ?? "") is { } person && person.Client == me.Client ? person : null;

    private static string Checked(string? role) => role is "look" or "approve" or "owner" ? role : throw new RejectedException("There is no such role.");

    private void RecordTeam(Account me, string kind, Account account, string what, HttpContext context)
    {
        Main.GetService<AuditLog>()?.Write(kind, new { account.Name, account.MayApprove, account.IsOwner, id = me.Client, by = me.Name, from = AddressOf(context) });
        Log(me, what, context);
    }
}
