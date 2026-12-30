using System.Globalization;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Accounts;

/// <summary>Signing in, and what an administrator does with the accounts.</summary>
internal static class AccountPages
{
    private sealed record Login(string? Token, string? Name, string? Password);
    private sealed record Joining(string? Code, string? Password);
    private const string NoAddress = "The people of clients approve fixes with a passkey, at an address of their own. Set \"clientAccess\" in the settings of this hub first.";

    private sealed record NewAccount(string? Name, Role Role, string? Client, string? Email, bool Mail, bool MayApprove, bool IsOwner);

    /// <param name="Mail">Sends it to the person, instead of showing it here.</param>
    private sealed record NewCode(bool Mail);
    private sealed record NewEmail(string? Email);
    private sealed record NewRight(bool May, bool IsOwner);
    private sealed record Named(string? Name);
    private sealed record NewOwner(string? Client);
    private sealed record NewLimits(int? MostServers, long? MonthlyAi, DateOnly? LastDay);
    private sealed record MoreAi(long Amount);
    private sealed record NewKey(string? Key);
    private sealed record NewRole(Role Role);
    private sealed record NewPassword(string? Old, string? Password);

    /// <summary>A request without anything to say. Reading it as JSON makes sure that another website cannot send it with a plain form.</summary>
    private sealed record Nothing;

    private const string NotRight = "The name or the password is not right. After several wrong ones, even the right one has to wait some minutes.";
    private const string NoCode = "This code is not good any more. It works once and for three days. An administrator can make a new one.";

    /// <summary>The routes for people who are not signed in yet.</summary>
    public static void MapSignIn(WebApplication app, string token)
    {
        app.MapPost("/api/login", async Task<IResult> (Login login, HttpContext context) =>
        {
            if (login.Name is null)
            {
                if (DashboardAuth.Matches((login.Token ?? "").Trim(), token))
                {
                    await DashboardAuth.SignInAsync(context, null);
                    return TypedResults.NoContent();
                }

                await Task.Delay(500);
                return TypedResults.Unauthorized();
            }

            if (context.RequestServices.GetService<AccountBook>() is not { } book) return TypedResults.Unauthorized();
            return await TryAsync(async () =>
            {
                if (await book.CheckAsync(login.Name, login.Password ?? "", TellOfTries(context.RequestServices), context.RequestAborted) is not { } account) return Problem(NotRight, 401);
                book.SignedIn(account.Id);
                Record(context.RequestServices, "signed_in", new { account.Name });
                Log(context.RequestServices)?.Write(account.Client, account.Name, "signed in", isTeam: false);
                await DashboardAuth.SignInAsync(context, account);
                return TypedResults.NoContent();
            });
        });
        app.MapPost("/api/invited", IResult (Joining joining, IServiceProvider services) =>
            services.GetService<AccountBook>()?.Invited(joining.Code ?? "") is { } account ? Json(new { account.Name, account.Role }) : Problem(NoCode, 404));
        app.MapPost("/api/join", async Task<IResult> (Joining joining, HttpContext context) => await TryAsync(async () =>
        {
            if (context.RequestServices.GetService<AccountBook>() is not { } book || await book.JoinAsync(joining.Code ?? "", joining.Password ?? "", context.RequestAborted) is not { } account) return Problem(NoCode, 404);
            Tell(context.RequestServices, $"{account.Name} chose a password and can sign in now, as {Describe(account.Role)}. If that was not {account.Name}, remove the account under People.");
            Record(context.RequestServices, "password_chosen", new { account.Name });
            Log(context.RequestServices)?.Write(account.Client, account.Name, "chose a password", isTeam: false);
            await DashboardAuth.SignInAsync(context, account);
            return TypedResults.NoContent();
        }));
    }

    private static string Allowed(Account account) => account.IsOwner ? $"made {account.Name} an owner of the servers of this client" : $"let {account.Name} approve fixes";

    /// <summary>Who is signed in, for the page.</summary>
    public static object Me(HttpContext context) => new { context.User.Identity!.Name, Role = Rights.RoleOf(context.User), HasAccount = DashboardAuth.AccountOf(context) is not null, IsClient = Reach.IsClient(context.User), IsForCustomers = context.RequestServices.GetService<Hub>()?.IsForCustomers == true, Client = ClientOf(context)?.Name, Ai = AiFor(context), AiKey = ClientOf(context) is { } client ? context.RequestServices.GetService<AiKeys>()?.Of(client.Id) : null, Access = AccessFor(context), MayApprove = context.RequestServices.GetService<ClientDecisions>()?.May(context) == true,
        IsOwner = context.RequestServices.GetService<ClientOrders>()?.IsOwner(context) == true, MustSign = MustSign(context), ApprovalPage = Reach.IsClient(context.User) ? context.RequestServices.GetService<Settings>()?.ClientAccess.ApprovalPage.TrimEnd('/') : null };

    /// <summary>Whether the servers of this owner do not know yet who may approve. While none of them would ask, there is no hurry.</summary>
    private static bool MustSign(HttpContext context)
    {
        if (context.RequestServices.GetService<ClientOrders>()?.IsOwner(context) != true || context.RequestServices.GetService<PeopleBook>() is not { } lists || Reach.ClientOf(context.User) is not { } client) return false;
        var last = lists.Latest(client)?.List;
        return lists.ToSign(client) is { } list && list != last && (last is not null || context.RequestServices.GetService<Hub>()?.MembersOf(client).Any(m => m.NeedsOwner) == true);
    }

    private static Client? ClientOf(HttpContext context) => Reach.ClientOf(context.User) is { } id ? context.RequestServices.GetService<ClientBook>()?.Find(id) : null;

    /// <summary>For somebody of a client: until when, and whom to ask.</summary>
    /// <returns>Null when it does not end.</returns>
    private static object? AccessFor(HttpContext context) => ClientOf(context) is { LastDay: { } last } client
        ? new { LastDay = last, HasEnded = !context.RequestServices.GetRequiredService<ClientBook>().HasAccess(client.Id), Ask = context.RequestServices.GetService<Settings>()?.ClientAccess.Contact ?? "" } : null;

    /// <summary>What somebody of a client learns about the AI: a share and a day, and no numbers.</summary>
    /// <returns>Null when there is no limit.</returns>
    private static object? AiFor(HttpContext context) =>
        ClientOf(context) is { } client && context.RequestServices.GetService<ClientUse>()?.Of(client.Id) is { } use && client.AmountIn(use.Month) is { } amount ? new { Percent = use.PercentOf(amount), use.ResetsOn, IsNone = amount == 0 } : null;

    public static void Map(RouteGroupBuilder api, IServiceProvider services)
    {
        api.MapGet("/me", (HttpContext context) => Json(Me(context))).ForClients();
        api.MapGet("/me/log", (HttpContext context, long? before) => LogOf(context, before)).ForClients();
        if (services.GetService<AccountBook>() is not { } book) return;

        api.MapPost("/me/password", async Task<IResult> (NewPassword wanted, HttpContext context) => await TryAsync(async () =>
        {
            if (DashboardAuth.AccountOf(context) is not { } me) return Problem("You signed in with the token, which has no password.", 409);
            if (await book.ChangePasswordAsync(me, wanted.Old ?? "", wanted.Password ?? "", TellOfTries(context.RequestServices), context.RequestAborted) is not { } changed) return Problem("The old password is not right.", 409);
            Record(context.RequestServices, "password_changed", new { changed.Name });
            Log(context.RequestServices)?.Write(changed.Client, changed.Name, "changed their password", isTeam: false);
            // This browser stays signed in, and all others are out.
            await DashboardAuth.SignInAsync(context, changed);
            return TypedResults.NoContent();
        })).Needs(Role.Viewer).ForClients();

        var (clients, hub) = (services.GetService<ClientBook>(), services.GetService<Hub>());
        if (clients is not null && hub is not null) MapClients(api, clients, hub, book);
        else clients = null;

        var alerts = services.GetService<ClientAlerts>();
        var accounts = api.MapGroup("/accounts");
        accounts.MapGet("", (HttpContext context, Settings settings) => Json(new
        {
            Accounts = book.All.Select(a => new { a.Id, a.Name, a.Role, a.Client, a.AddedAt, a.LastSignIn, HasPassword = a.Password.Length > 0, Passkeys = a.Passkeys.Count, CodeUntil = a.Code.Length > 0 ? a.CodeUntil : (DateTimeOffset?)null, IsMe = a.Id == DashboardAuth.AccountOf(context)?.Id,
                a.Email, a.MailOn, Browsers = a.Passkeys.Sum(p => p.Devices.Count), a.MayApprove, a.IsOwner, MailProblem = alerts?.ProblemOf(a.Id) ?? "" }),
            // Null when this is no hub.
            Clients = clients?.All.ToList().Select(c => Describe(IsOwned(c.Id) ? c with { IsOwned = true } : c, hub!, services.GetService<ClientUse>(), services.GetService<AiKeys>())),
            // Where the people of clients sign in. Empty: on this dashboard.
            Entrance = settings.ClientAccess.Enabled ? settings.ClientAccess.Url.TrimEnd('/') : "",
            // Whether they can get alerts, and by e-mail.
            HasAlerts = alerts is not null, HasMail = alerts is { HasMail: true },
            // The other ways in, which only the settings on the server change.
            Phones = settings.Phone.Enabled ? settings.Phones.Select(p => new { p.Name, HasOwner = p.Account.Length > 0, Owner = book.Find(p.Account)?.Name }) : [],
            Telegram = settings.Telegram.Enabled ? new { HasOwner = settings.Telegram.Account.Length > 0, Owner = book.FindByName(settings.Telegram.Account)?.Name } : null,
        })).Needs(Role.Administrator);
        accounts.MapPost("", async Task<IResult> (NewAccount wanted, HttpContext context) => await TryAsync(async () =>
        {
            // An unknown client must never become the team.
            var client = wanted.Client is { Length: > 0 } id ? clients?.Find(id) ?? throw new RejectedException("This client is not there any more.") : null;
            if (wanted.Mail) CheckMail(client?.Id ?? "", (wanted.Email ?? "").Trim());
            if (wanted.MayApprove && client is null) throw new RejectedException("This is only for the people of a client. For your team, choose a role.");
            if (wanted.MayApprove && !context.RequestServices.GetRequiredService<Settings>().ClientAccess.Enabled) throw new RejectedException(NoAddress);
            if (client is not null) OwnersDecide(client.Id);
            var (account, code) = book.Add(wanted.Name ?? "", wanted.Role, client?.Id ?? "", wanted.Email ?? "");
            Changed(context, "account_added", account, $"added the account {account.Name}, as {Describe(account.Role)}{(client is null ? "" : $" of the client {client.Name}")}");
            if (wanted.MayApprove && book.SetMayApprove(account.Id, true, wanted.IsOwner) is { } allowed) Changed(context, "account_approve", allowed, Allowed(allowed));
            return await HandOutAsync(account, code, wanted.Mail, true, context);
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/role", IResult (string id, NewRole wanted, HttpContext context) => Try(() =>
        {
            if (IsMe(context, id)) return Problem("You cannot change your own role. Another administrator can, or whoever signs in with the token.", 409);
            if (book.SetRole(id, wanted.Role) is not { } account) return TypedResults.NotFound();
            Changed(context, "account_role", account, $"made {account.Name} {Describe(account.Role)}");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/email", IResult (string id, NewEmail wanted, HttpContext context) => Try(() =>
        {
            if (wanted.Email is { Length: > 0 }) OwnersDecide(book.Find(id)?.Client ?? "");
            if (book.SetEmail(id, wanted.Email ?? "") is not { } account) return TypedResults.NotFound();
            Changed(context, "account_email", account, account.Email.Length > 0 ? $"wrote an e-mail address for the alerts of {account.Name}" : $"removed the e-mail address of {account.Name}");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/approve", IResult (string id, NewRight wanted, HttpContext context, Settings settings) => Try(() =>
        {
            if (wanted.May) OwnersDecide(book.Find(id)?.Client ?? "");
            if (wanted.May && !settings.ClientAccess.Enabled) return Problem(NoAddress, 409);
            if (book.SetMayApprove(id, wanted.May, wanted.IsOwner) is not { } account) return TypedResults.NotFound();
            Changed(context, "account_approve", account, wanted.May ? Allowed(account) : $"does not let {account.Name} approve fixes any more");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/code", async Task<IResult> (string id, NewCode wanted, HttpContext context) => await TryAsync(async () =>
        {
            if (IsMe(context, id)) return Problem("Change your own password instead.", 409);
            // Whoever has the code can sign in as this person.
            if (!wanted.Mail && IsOwned(book.Find(id)?.Client ?? "")) throw new RejectedException("This client has an owner, so only the person gets the link, by e-mail. Without an e-mail address, another owner of the client makes a new link. If there is no other one, remove the client and its servers and begin anew.");
            // Before the old passkeys end.
            if (wanted.Mail && book.Find(id) is { } person) CheckMail(person.Client, person.Email);
            var isNew = book.Find(id) is { Passkeys.Count: 0, LastSignIn: null };
            if (book.Invite(id) is not var (account, code)) return TypedResults.NotFound();
            Changed(context, "account_code", account, $"made a new code for {account.Name}, whose old {(account.Client.Length > 0 ? "password and passkeys no longer work" : "password no longer works")}");
            return await HandOutAsync(account, code, wanted.Mail, isNew, context);
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/remove", IResult (string id, Nothing _, HttpContext context) => Try(() =>
        {
            if (IsMe(context, id)) return Problem("You cannot remove your own account. Another administrator can, or whoever signs in with the token.", 409);
            IsOwned(book.Find(id)?.Client ?? "");
            if (book.Remove(id) is not { } account) return TypedResults.NotFound();
            Changed(context, "account_removed", account, $"removed the account {account.Name}");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);

        // Otherwise somebody of the team could let themselves in there. The first owner is invited from here, and one who lost every passkey gets a new code, which ends the old ones.
        void OwnersDecide(string client)
        {
            if (IsOwned(client)) throw new RejectedException("This client has an owner, who decides about its people. You can remove somebody, or send a new link to somebody who lost every passkey.");
        }

        // Kept, because the team could remove the owner first.
        bool IsOwned(string client)
        {
            if (hub is not { IsForCustomers: true } || clients?.Find(client) is not { } its) return false;
            if (its.IsOwned) return true;
            if (!book.Of(client).Any(a => a is { IsOwner: true, Passkeys.Count: > 0 }) && services.GetService<PeopleBook>()?.Latest(client) is null) return false;
            clients.Own(client);
            return true;
        }

        void CheckMail(string client, string email)
        {
            if (alerts is not { HasMail: true }) throw new RejectedException("This hub cannot send invitations. It needs \"email\" and \"clientAccess\" in its settings.");
            if (client.Length == 0) throw new RejectedException("Only the people of clients get their invitation by e-mail.");
            if (email.Length == 0) throw new RejectedException("There is no e-mail address for this person yet.");
        }

        // By mail, nobody but the person gets the code. When it cannot be sent, the administrator gets it, because there is no other way to it.
        async Task<IResult> HandOutAsync(Account account, string code, bool byMail, bool isNew, HttpContext context)
        {
            var problem = "";
            if (byMail)
            {
                try
                {
                    // Not tied to the request, because the code is made already.
                    await alerts!.InviteAsync(account, code, isNew, CancellationToken.None);
                    Record(context.RequestServices, "invitation_mailed", new { account.Name, to = account.Email, by = context.User.Identity!.Name });
                    LogTeam(context, account.Client, $"sent {account.Name} the link by e-mail", detail: account.Email);
                    return Json(new { account.Id, account.Name, SentTo = account.Email, Until = account.CodeUntil });
                }
                catch (IOException e)
                {
                    problem = e.Message;
                    if (IsOwned(account.Client)) return Problem($"The link was not sent, and the old passkeys do not work any more. Try again. {problem}", 502);
                }
            }

            return Json(new { account.Id, account.Name, Code = code, Until = account.CodeUntil, Problem = problem });
        }
    }

    private static object Describe(Client client, Hub hub, ClientUse? uses, AiKeys? keys)
    {
        var use = uses?.Of(client.Id);
        var amount = use is null ? null : client.AmountIn(use.Month);
        return new
        {
            client.Id, client.Name, Servers = hub.MembersOf(client.Id).Select(m => m.Name), client.MostServers, client.MonthlyAi, client.LastDay, client.IsOwned, TeamLooksUntil = hub.LetsTeamLook?.Invoke(client.Id) == true ? client.TeamLooksUntil : null, AiKey = keys?.Of(client.Id),
            Ai = use is null ? null : new { use.Counted, use.Answers, use.IsEstimated, use.ResetsOn, Amount = amount, Granted = amount - client.MonthlyAi, Percent = amount is { } most ? use.PercentOf(most) : (int?)null },
        };
    }

    /// <summary>For administrators of the team: the clients, and which servers each of them sees.</summary>
    /// <summary>With a key, all questions about the servers go to the account that it belongs to, with pieces of their logs.</summary>
    private const string OwnKey = "On this hub, only the people of the client choose its AI key.";

    private static void MapClients(RouteGroupBuilder api, ClientBook clients, Hub hub, AccountBook book)
    {
        api.MapPost("/clients", IResult (Named wanted, HttpContext context) => Try(() =>
        {
            var client = clients.Add(wanted.Name ?? "");
            Record(context.RequestServices, "client_added", new { client.Id, client.Name, by = context.User.Identity!.Name });
            LogTeam(context, client.Id, $"added the client {client.Name}", isForTeam: true);
            return Json(client);
        })).Needs(Role.Administrator);
        api.MapPost("/clients/{id}/name", IResult (string id, Named wanted, HttpContext context) => Try(() =>
        {
            if (clients.Rename(id, wanted.Name ?? "") is not { } client) return TypedResults.NotFound();
            Record(context.RequestServices, "client_renamed", new { client.Id, client.Name, by = context.User.Identity!.Name });
            LogTeam(context, client.Id, $"named the client {client.Name}", isForTeam: true);
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        api.MapPost("/clients/{id}/remove", IResult (string id, Nothing _, HttpContext context) => Try(() =>
        {
            if (book.All.Any(a => a.Client == id) || hub.MembersOf(id).Count > 0) return Problem("This client still has people or servers. Remove the people and take the servers away first.", 409);
            if (clients.Remove(id) is not { } client) return TypedResults.NotFound();
            context.RequestServices.GetService<ClientUse>()?.Forget(id);
            context.RequestServices.GetService<AiKeys>()?.Remove(id);
            context.RequestServices.GetService<PeopleBook>()?.Forget(id);
            Log(context.RequestServices)?.Forget(id);
            Record(context.RequestServices, "client_removed", new { client.Id, client.Name, by = context.User.Identity!.Name });
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        api.MapGet("/clients/{id}/log", IResult (string id, long? before, HttpContext context) =>
            hub.LetsTeamLook?.Invoke(id) == false ? Problem("The customer has not allowed you to look, and this names what happened on its servers.", 403)
            : clients.Find(id) is { } client && Log(context.RequestServices) is { } log ? Json(log.Read(client.Id, before, forTeam: true)) : TypedResults.NotFound()).Needs(Role.Administrator);
        api.MapPost("/clients/{id}/limits", IResult (string id, NewLimits wanted, HttpContext context) => Try(() =>
        {
            if (clients.SetLimits(id, wanted.MostServers, wanted.MonthlyAi, wanted.LastDay) is not { } client) return TypedResults.NotFound();
            Record(context.RequestServices, "client_limits", new { client.Id, client.Name, client.MostServers, client.MonthlyAi, client.LastDay, by = context.User.Identity!.Name });
            LogTeam(context, id, "changed the limits", isForTeam: true, detail: string.Create(CultureInfo.InvariantCulture,
                $"servers: {(client.MostServers is { } most ? $"{most} at most" : "no limit")}, AI in a month: {(client.MonthlyAi is { } ai ? $"{ai:N0} tokens" : "no limit")}, last day: {(client.LastDay is { } last ? ClientAi.Day(last) : "none")}"));
            var has = hub.MembersOf(id).Count;
            return Json(new { Warning = string.Join(' ', new[]
            {
                has > client.MostServers ? $"{client.Name} has {has} servers, which is more than {client.MostServers}. It keeps them all, and gets no further one." : "",
                clients.HasAccess(id) ? "" : "The last day is over, so this client has no access now.",
            }.Where(w => w.Length > 0)) });
        })).Needs(Role.Administrator);
        api.MapPost("/clients/{id}/more-ai", IResult (string id, MoreAi wanted, HttpContext context) => Try(() =>
        {
            if (context.RequestServices.GetService<ClientUse>() is not { } use || clients.Grant(id, use.Month, wanted.Amount) is not { } client) return TypedResults.NotFound();
            Record(context.RequestServices, "client_more_ai", new { client.Id, client.Name, wanted.Amount, client.Extra!.Month, by = context.User.Identity!.Name });
            LogTeam(context, id, "granted more AI for this month", isForTeam: true, detail: string.Create(CultureInfo.InvariantCulture, $"{wanted.Amount:N0} tokens"));
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        api.MapPost("/clients/{id}/ai-key", async Task<IResult> (string id, NewKey wanted, HttpContext context) => await TryAsync(async () =>
        {
            if (hub.IsForCustomers) return Problem(OwnKey, 403);
            if (context.RequestServices.GetService<AiKeys>() is not { } keys || clients.Find(id) is not { } client) return TypedResults.NotFound();
            var key = await keys.SetAsync(id, wanted.Key ?? "", () => clients.Find(id) is not null, context.RequestAborted);
            var by = context.User.Identity!.Name!;
            Record(context.RequestServices, "client_ai_key", new { client.Id, client.Name, key.LastFour, by });
            LogTeam(context, id, $"set an AI key, which ends with {key.LastFour}");
            Tell(context.RequestServices, $"{Who(by)} set an AI key for the client {client.Name}. Its servers use this key now.");
            return Json(key);
        })).Needs(Role.Administrator);
        api.MapPost("/clients/{id}/ai-key/remove", IResult (string id, Nothing _, HttpContext context) => Try(() =>
        {
            if (hub.IsForCustomers) return Problem(OwnKey, 403);
            if (clients.Find(id) is not { } client || context.RequestServices.GetService<AiKeys>()?.Remove(id) != true) return TypedResults.NotFound();
            var by = context.User.Identity!.Name!;
            Record(context.RequestServices, "client_ai_key_removed", new { client.Id, client.Name, by });
            LogTeam(context, id, "removed the AI key");
            Tell(context.RequestServices, $"{Who(by)} removed the AI key of the client {client.Name}. Its servers use the AI of the hub again.");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        api.MapPost("/hub/servers/{name}/client", IResult (string name, NewOwner wanted, HttpContext context) => Try(() =>
        {
            var client = wanted.Client is { Length: > 0 } id ? clients.Find(id) ?? throw new RejectedException("This client is not there any more.") : null;
            var (before, label) = (clients.Find(hub.ClientOf(name)), hub.LabelOf(name));
            if (!hub.SetClient(name, client)) return TypedResults.NotFound();
            if (client == before) return TypedResults.NoContent();
            var by = context.User.Identity!.Name!;
            Record(context.RequestServices, "server_client", new { server = name, client = client?.Name ?? "", id = client?.Id ?? "", by });
            if (before is not null) LogTeam(context, before.Id, $"took the server {label} away", label);
            if (client is not null) LogTeam(context, client.Id, $"added the server {name}", name);
            Tell(context.RequestServices, $"{Who(by)} {(client is null ? $"took {name} away from the client {before?.Name}" : $"gave {name} to the client {client.Name}, whose people see it now")}.");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
    }

    internal static string Who(string by) => by == Dashboard.By ? "Somebody with the token of the dashboard" : by;

    public static string Describe(Role role) => role switch { Role.Viewer => "a viewer", Role.Operator => "an operator", _ => "an administrator" };

    /// <summary>Everybody hears when somebody guesses passwords.</summary>
    public static Action<Account> TellOfTries(IServiceProvider services) => account =>
    {
        Record(services, "wrong_passwords", new { account.Name });
        Log(services)?.Write(account.Client, "Somebody", $"tried several wrong passwords for {account.Name}", isTeam: false);
        Tell(services, $"Somebody tried several wrong passwords for the account {account.Name} on the dashboard. It has to wait after each further one.");
    };

    private static bool IsMe(HttpContext context, string id) => DashboardAuth.AccountOf(context)?.Id == id;

    /// <summary>Somebody who got in could give themselves an account, so every channel is told.</summary>
    private static void Changed(HttpContext context, string kind, Account account, string what)
    {
        var by = context.User.Identity!.Name!;
        Record(context.RequestServices, kind, new { account.Name, account.Role, account.MayApprove, by });
        LogTeam(context, account.Client, what);
        Tell(context.RequestServices, $"{Who(by)} {what}.");
    }

    private static void Record(IServiceProvider services, string kind, object data) => services.GetService<AuditLog>()?.Write(kind, data);

    private static ClientLog? Log(IServiceProvider services) => services.GetService<ClientLog>();

    /// <summary>For what somebody of the team did with a client.</summary>
    private static void LogTeam(HttpContext context, string client, string what, string server = "", string detail = "", bool isForTeam = false) =>
        Log(context.RequestServices)?.Write(client, Who(context.User.Identity!.Name!), what, isTeam: true, server, detail, isForTeam);

    /// <summary>A server that is removed from the hub is taken away from its client too.</summary>
    internal static void LogRemoved(HttpContext context, string client, string server) => LogTeam(context, client, $"removed the server {server}", server);

    /// <summary>What happened with the client of the person who is signed in. Nothing after its last day, because it names servers.</summary>
    internal static IResult LogOf(HttpContext context, long? before) =>
        ClientOf(context) is { } client && context.RequestServices.GetRequiredService<ClientBook>().HasAccess(client.Id) && Log(context.RequestServices) is { } log ? Json(log.Read(client.Id, before, forTeam: false)) : TypedResults.NotFound();

    private static void Tell(IServiceProvider services, string text)
    {
        foreach (var announcer in services.GetServices<IAnnouncer>()) announcer.Announce($"🟠 {Environment.MachineName.ToLowerInvariant()}: {text}");
    }

    private static IResult Try(Func<IResult> change)
    {
        try
        {
            return change();
        }
        catch (RejectedException e)
        {
            return Problem(e.Message, 400);
        }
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
