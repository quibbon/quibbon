using Guardkeep.Fleet;
using Guardkeep.Incidents;

namespace Guardkeep.Accounts;

/// <summary>Signing in, and what an administrator does with the accounts.</summary>
internal static class AccountPages
{
    private sealed record Login(string? Token, string? Name, string? Password);
    private sealed record Joining(string? Code, string? Password);
    private sealed record NewAccount(string? Name, Role Role);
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
            await DashboardAuth.SignInAsync(context, account);
            return TypedResults.NoContent();
        }));
    }

    /// <summary>Who is signed in, for the page.</summary>
    public static object Me(HttpContext context) => new { context.User.Identity!.Name, Role = Rights.RoleOf(context.User), HasAccount = DashboardAuth.AccountOf(context) is not null };

    public static void Map(RouteGroupBuilder api, IServiceProvider services)
    {
        api.MapGet("/me", (HttpContext context) => Json(Me(context)));
        if (services.GetService<AccountBook>() is not { } book) return;

        api.MapPost("/me/password", async Task<IResult> (NewPassword wanted, HttpContext context) => await TryAsync(async () =>
        {
            if (DashboardAuth.AccountOf(context) is not { } me) return Problem("You signed in with the token, which has no password.", 409);
            if (await book.ChangePasswordAsync(me, wanted.Old ?? "", wanted.Password ?? "", TellOfTries(context.RequestServices), context.RequestAborted) is not { } changed) return Problem("The old password is not right.", 409);
            Record(context.RequestServices, "password_changed", new { changed.Name });
            // This browser stays signed in, and all others are out.
            await DashboardAuth.SignInAsync(context, changed);
            return TypedResults.NoContent();
        })).Needs(Role.Viewer);

        var accounts = api.MapGroup("/accounts");
        accounts.MapGet("", (HttpContext context, Settings settings) => Json(new
        {
            Accounts = book.All.Select(a => new { a.Id, a.Name, a.Role, a.AddedAt, a.LastSignIn, HasPassword = a.Password.Length > 0, CodeUntil = a.Code.Length > 0 ? a.CodeUntil : (DateTimeOffset?)null, IsMe = a.Id == DashboardAuth.AccountOf(context)?.Id }),
            // The other ways in, which only the settings on the server change.
            Phones = settings.Phone.Enabled ? settings.Phones.Select(p => new { p.Name, HasOwner = p.Account.Length > 0, Owner = book.Find(p.Account)?.Name }) : [],
            Telegram = settings.Telegram.Enabled ? new { HasOwner = settings.Telegram.Account.Length > 0, Owner = book.FindByName(settings.Telegram.Account)?.Name } : null,
        })).Needs(Role.Administrator);
        accounts.MapPost("", IResult (NewAccount wanted, HttpContext context) => Try(() =>
        {
            var (account, code) = book.Add(wanted.Name ?? "", wanted.Role);
            Changed(context, "account_added", account, $"added the account {account.Name}, as {Describe(account.Role)}");
            return Json(new { account.Id, account.Name, Code = code, Until = account.CodeUntil });
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/role", IResult (string id, NewRole wanted, HttpContext context) => Try(() =>
        {
            if (IsMe(context, id)) return Problem("You cannot change your own role. Another administrator can, or whoever signs in with the token.", 409);
            if (book.SetRole(id, wanted.Role) is not { } account) return TypedResults.NotFound();
            Changed(context, "account_role", account, $"made {account.Name} {Describe(account.Role)}");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/code", IResult (string id, Nothing _, HttpContext context) => Try(() =>
        {
            if (IsMe(context, id)) return Problem("Change your own password instead.", 409);
            if (book.Invite(id) is not var (account, code)) return TypedResults.NotFound();
            Changed(context, "account_code", account, $"made a new code for {account.Name}, whose old password no longer works");
            return Json(new { account.Id, account.Name, Code = code, Until = account.CodeUntil });
        })).Needs(Role.Administrator);
        accounts.MapPost("/{id}/remove", IResult (string id, Nothing _, HttpContext context) => Try(() =>
        {
            if (IsMe(context, id)) return Problem("You cannot remove your own account. Another administrator can, or whoever signs in with the token.", 409);
            if (book.Remove(id) is not { } account) return TypedResults.NotFound();
            Changed(context, "account_removed", account, $"removed the account {account.Name}");
            return TypedResults.NoContent();
        })).Needs(Role.Administrator);
    }

    public static string Describe(Role role) => role switch { Role.Viewer => "a viewer", Role.Operator => "an operator", _ => "an administrator" };

    /// <summary>Everybody hears when somebody guesses passwords.</summary>
    public static Action<Account> TellOfTries(IServiceProvider services) => account =>
    {
        Record(services, "wrong_passwords", new { account.Name });
        Tell(services, $"Somebody tried several wrong passwords for the account {account.Name} on the dashboard. It has to wait after each further one.");
    };

    private static bool IsMe(HttpContext context, string id) => DashboardAuth.AccountOf(context)?.Id == id;

    /// <summary>Somebody who got in could give themselves an account, so every channel is told.</summary>
    private static void Changed(HttpContext context, string kind, Account account, string what)
    {
        var by = context.User.Identity!.Name!;
        Record(context.RequestServices, kind, new { account.Name, account.Role, by });
        Tell(context.RequestServices, $"{(by == Dashboard.By ? "Somebody with the token of the dashboard" : by)} {what}.");
    }

    private static void Record(IServiceProvider services, string kind, object data) => services.GetService<AuditLog>()?.Write(kind, data);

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
