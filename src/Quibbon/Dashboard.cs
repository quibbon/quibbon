using System.IO.Compression;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Watches;

namespace Quibbon;

/// <summary>One long random token opens the dashboard. It is made on the first start and only readable on the server itself. The people of a team have
/// accounts besides it.</summary>
public static class DashboardAuth
{
    public static string LoadOrCreateToken(string path)
    {
        if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: >= 32 } token) return token;
        token = RandomNumberGenerator.GetHexString(48, lowercase: true);
        File.WriteAllText(path, token);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return token;
    }

    private const string TokenMark = "token";
    internal const string AccountId = "account", AccountStamp = "stamp";

    /// <summary>What the sign-ins of this Quibbon are checked against.</summary>
    private sealed record Keys(string Token, AccountBook? Accounts)
    {
        /// <summary>With another token, the sign-ins with the old one end.</summary>
        public string Mark { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"sign-in {Token}")))[..16];
    }

    /// <param name="id">Of this Quibbon.</param>
    /// <param name="accounts">Null: there is only the token.</param>
    /// <param name="signIns">Null: they end with this process.</param>
    public static void AddTo(IServiceCollection services, string id, string token, AccountBook? accounts = null, SignIns? signIns = null)
    {
        var keys = new Keys(token, accounts);
        services.AddSingleton(keys);
        if (accounts is not null) services.AddSingleton(accounts);
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            // Browsers share cookies between the ports of one address, and with SSH tunnels every server is 127.0.0.1.
            options.Cookie.Name = $"quibbon-{id[..8]}";
            options.Cookie.HttpOnly = true;
            // Strict, together with OwnPagesOnly, keeps other websites from pressing buttons here.
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.ExpireTimeSpan = TimeSpan.FromDays(7);
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            (signIns ?? new SignIns(null, TimeProvider.System)).Guard(options, user => Current(user, keys));
        });
        // Versions without roles let everybody do everything. So they cannot read these sign-ins, should somebody go back to one.
        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme).Configure<IDataProtectionProvider>((options, keeper) => options.TicketDataFormat = new TicketDataFormat(keeper.CreateProtector("Quibbon.SignIn.WithRole")));
        services.AddAuthorization();
    }

    private static ClaimsPrincipal? Current(ClaimsPrincipal user, Keys keys) =>
        user.FindFirstValue(AccountId) is { } id ? keys.Accounts?.Find(id) is { } account && account.Stamp == user.FindFirstValue(AccountStamp) ? PrincipalOf(account) : null
        : user.FindFirstValue(TokenMark) == keys.Mark ? OfToken(keys) : null;

    private static ClaimsPrincipal PrincipalOf(Account account) => New(account.Name, account.Role, [new Claim(AccountId, account.Id), new Claim(AccountStamp, account.Stamp), .. Reach.ClaimsOf(account)]);

    /// <summary>Whoever can read the token is root on the server, so there is nothing to keep from them.</summary>
    private static ClaimsPrincipal OfToken(Keys keys) => New(Dashboard.By, Role.Administrator, new Claim(TokenMark, keys.Mark));

    private static ClaimsPrincipal New(string name, Role role, params Claim[] more) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role.ToString()), .. more], CookieAuthenticationDefaults.AuthenticationScheme));

    /// <param name="account">Null: with the token.</param>
    internal static Task SignInAsync(HttpContext context, Account? account) =>
        context.SignInAsync(account is null ? OfToken(context.RequestServices.GetRequiredService<Keys>()) : PrincipalOf(account), new AuthenticationProperties { IsPersistent = true });

    /// <returns>Null when this is no sign-in with an account.</returns>
    internal static Account? AccountOf(HttpContext context) => context.User.FindFirstValue(AccountId) is { } id ? context.RequestServices.GetService<AccountBook>()?.Find(id) : null;

    /// <summary>Asks again who is there, before something for which a browser that was left open is not enough.</summary>
    /// <param name="secret">The password of the account, or the token for who signed in with it.</param>
    internal static async Task<bool> IsStillAsync(HttpContext context, string secret)
    {
        if (context.User.FindFirstValue(AccountId) is null) return Matches(secret.Trim(), context.RequestServices.GetRequiredService<Keys>().Token);
        return AccountOf(context) is { } account && await context.RequestServices.GetRequiredService<AccountBook>().CheckAsync(account.Name, secret, AccountPages.TellOfTries(context.RequestServices), context.RequestAborted) is { } same && same.Id == account.Id;
    }

    public static bool Matches(string given, string token) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

public static class Dashboard
{
    /// <summary>The name in the browser. The command and the folders are called quibbon.</summary>
    public const string Product = "Quibbon";

    /// <summary>The license wants everybody who uses a changed Quibbon over a network to find its source code. Whoever changes it sets
    /// <c>RepositoryUrl</c> in Directory.Build.props to their own.</summary>
    internal static readonly string Source = typeof(Dashboard).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "RepositoryUrl")?.Value ?? "";

    internal const string By = "dashboard";

    /// <param name="Client">With a question about several servers: the client that has them. Empty: those of the team.</param>
    private sealed record Message(string? Text, string? Client = null);

    /// <param name="Line">What the server showed: its id, with its address if the hub is to call it.</param>
    private sealed record NewServer(string Name, string Line);

    /// <param name="Plan">The id of the list that the person has seen.</param>
    private sealed record StartUpdates(string? Plan, List<string>? Servers);
    private sealed record NewPlan(bool IsOn, string? Day, string? At);
    private sealed record NewPage(string? Title, string? Note, List<StatusSite?>? Sites);

    internal static void AddSafetyHeaders(HttpResponse response)
    {
        response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; font-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.CacheControl = "no-store";
    }

    public static void Map(WebApplication app, string token)
    {
        app.Use(async (context, next) =>
        {
            AddSafetyHeaders(context.Response);
            await next();
        });
        OwnPagesOnly.Use(app, app.Services.GetService<Settings>()?.Dashboard ?? new DashboardSettings());
        app.UseAuthentication();
        app.UseAuthorization();

        MapFile(app, "/", "index.html", "text/html; charset=utf-8");
        MapFile(app, "/app.js", "app.js", "text/javascript; charset=utf-8");
        MapLook(app);
        var pages = app.Services.GetService<StatusPages>();
        if (pages is not null) StatusPages.Map(app, pages);

        AccountPages.MapSignIn(app, token);

        // For the viewer on a person's PC, before anybody signed in: how a server is called on this hub. Only who has the id of a server can ask for it.
        app.MapGet("/api/where/{id}", Results<NotFound, Ok<string>> (string id, IServiceProvider services) =>
            services.GetService<Hub>()?.FindById(id) is { Server: not RemoteServer { IsConnected: false } } member ? TypedResults.Ok(member.Name) : TypedResults.NotFound());

        // For jobs on this server. The key in the address is all they need, and it is good for nothing else.
        foreach (var route in (string[])["/job/{key}", "/job/{key}/{code}"])
            app.MapMethods(route, ["GET", "POST"], IResult (string key, string? code, [FromServices] JobBook jobs) =>
                code is { Length: > 20 } || code?.All(char.IsAsciiLetterOrDigit) == false ? TypedResults.BadRequest() : jobs.Report(key, code ?? "") ? TypedResults.NoContent() : TypedResults.NotFound());

        var api = app.MapGroup("/api").RequireAuthorization().CheckRights();
        api.MapPost("/logout", async (HttpContext context) => await context.SignOutAsync()).Needs(Role.Viewer).ForClients();
        AccountPages.Map(api, app.Services);

        // On a hub, {server} is one of its servers, "local", or "fleet" for all together. Without a hub there is only "local".
        api.MapGet("/servers", (HttpContext context, IServiceProvider services) => ServersOf(services, phone: "", context)).ForClients();
        var server = api.MapGroup("/servers/{server}");
        MapReading(server);
        MapOrders((pattern, read) => MapCall(server.MapPost, pattern, read), withTalk: false);

        if (app.Services.GetService<Settings>()?.Terminal is { Enabled: true } terminal) TerminalPage.Map(app, api, terminal);
        if (pages is not null) MapStatus(api, pages, app.Services.GetRequiredService<Settings>());
        if (app.Services.GetService<Weekly>() is { } weekly) MapWeekly(api, weekly);
        if (app.Services.GetService<Hub>() is { } known) MapHub(api, known, app.Services.GetRequiredService<Rollout>());
    }

    /// <summary>Everything that changes something on a server, or could.</summary>
    /// <param name="withTalk">Also what <see cref="MapReading"/> has: asking the AI.</param>
    internal static void MapOrders(Action<string, Func<Func<string, string>, string, ServerRequest>> post, bool withTalk = true)
    {
        if (withTalk) MapTalk(post);
        post("/incidents/{id}/proposals/{proposal}/approve", (route, _) => new(ServerOperation.Approve, route("id")) { Proposal = route("proposal") });
        post("/incidents/{id}/proposals/{proposal}/decline", (route, _) => new(ServerOperation.Decline, route("id")) { Proposal = route("proposal") });
        post("/incidents/ignore", (_, text) => new(ServerOperation.Ignore) { Text = text });
        post("/incidents/hide", (_, text) => new(ServerOperation.Hide) { Text = text });
        post("/incidents/{id}/block-range", (route, _) => new(ServerOperation.BlockRange, route("id")));
        post("/incidents/{id}/block", (route, _) => new(ServerOperation.BlockAttacker, route("id")));
        post("/automations/{name}/run", (route, _) => new(ServerOperation.RunAutomation, route("name")));
        post("/automations", (_, text) => new(ServerOperation.SaveAutomation) { Text = text });
        post("/automations/{name}", (route, text) => new(ServerOperation.SaveAutomation, route("name")) { Text = text });
        post("/automations/{name}/delete", (route, _) => new(ServerOperation.DeleteAutomation, route("name")));
        post("/automations/{name}/pause", (route, text) => new(ServerOperation.PauseAutomation, route("name")) { Text = text });
        post("/auto-block", (_, text) => new(ServerOperation.SwitchAutoBlock) { Text = text });
        post("/rules-first", (_, text) => new(ServerOperation.SwitchRulesFirst) { Text = text });
        post("/website-rules", (_, text) => new(ServerOperation.SwitchWebsiteRules) { Text = text });
        post("/actions/{name}/mode", (route, text) => new(ServerOperation.ChooseMode, route("name")) { Text = text });
        post("/alerts/{name}", (route, text) => new(ServerOperation.SwitchAlerts, route("name")) { Text = text });
        post("/look", (_, _) => new(ServerOperation.LookAround));
        post("/new/{key}/leave", (route, _) => new(ServerOperation.LeaveNew, route("key")));
        post("/jobs", (_, text) => new(ServerOperation.SaveJob) { Text = text });
        post("/jobs/{id}/show", (route, _) => new(ServerOperation.ShowJob, route("id")));
        post("/jobs/{id}/remove", (route, _) => new(ServerOperation.RemoveJob, route("id")));
        post("/backups/{id}/test", (route, _) => new(ServerOperation.TestBackup, route("id")));
        post("/hardening/test", (_, _) => new(ServerOperation.TestHardening));
        post("/watched", (_, text) => new(ServerOperation.ChangeWatched) { Text = text });
        post("/notes", (_, text) => new(ServerOperation.AddNote) { Text = text });
        post("/incidents/{id}/notes", (route, text) => new(ServerOperation.AddNote, route("id")) { Text = text });
        post("/memory/search", (_, text) => new(ServerOperation.SearchMemory) { Text = text });
        post("/memory/count", (_, text) => new(ServerOperation.CleanMemory, "trial") { Text = text });
        post("/memory/clean", (_, text) => new(ServerOperation.CleanMemory) { Text = text });
        post("/memory/export", (_, _) => new(ServerOperation.ExportMemory));
        post("/memory/import", (_, text) => new(ServerOperation.ImportMemory) { Text = text });
        post("/memory/import/replace", (_, text) => new(ServerOperation.ImportMemory, "replace") { Text = text });
        post("/memory/ai", (_, text) => new(ServerOperation.SwitchMemory) { Text = text });
        post("/memory/{id}/forget", (route, _) => new(ServerOperation.Forget, route("id")));
        post("/blocks/{address}/remove", (route, _) => new(ServerOperation.Unblock, route("address")));
        post("/changes/{id}/undo", (route, _) => new(ServerOperation.Undo, route("id")));
    }

    private static void MapTalk(Action<string, Func<Func<string, string>, string, ServerRequest>> post)
    {
        post("/incidents", (_, text) => new(ServerOperation.Ask) { Text = text });
        post("/incidents/{id}/messages", (route, text) => new(ServerOperation.Say, route("id")) { Text = text });
    }

    /// <summary>What the page of a computer and the app on a phone have in common: looking, and asking the AI.</summary>
    internal static void MapReading(RouteGroupBuilder server)
    {
        MapCall(server.MapGet, "/state", (_, _) => new(ServerOperation.State));
        MapCall(server.MapGet, "/trends", (_, _) => new(ServerOperation.Trends));
        MapCall(server.MapGet, "/timeline", (_, _) => new(ServerOperation.Timeline));
        MapCall(server.MapGet, "/incidents", (_, _) => new(ServerOperation.Incidents));
        MapCall(server.MapGet, "/incidents/{id}", (route, _) => new(ServerOperation.Incident, route("id")));
        MapTalk((pattern, read) => MapCall(server.MapPost, pattern, read));
    }

    /// <param name="phone">The name of the phone that asks, or empty.</param>
    internal static IResult ServersOf(IServiceProvider services, string phone, HttpContext context) => Json(
        // Of the hub itself, clients learn nothing. When it is no hub any more, there is nothing for them.
        Reach.IsClient(context.User) ? new { IsHub = true, Phone = phone, Me = AccountPages.Me(context), Terminal = false, Id = "", Port = 0, Waiting = 0, Updates = (RolloutState?)null, LocalServer.Version, Servers = services.GetService<Hub>() is { } ofClients ? Cards(services, ofClients, context) : [] }
        : services.GetService<Hub>() is { } hub ? new { IsHub = true, Phone = phone, Me = AccountPages.Me(context), Terminal = HasTerminal(services, phone, context), services.GetRequiredService<Identity>().Id, Port = services.GetRequiredService<HubSettings>().AcceptCalls ? services.GetRequiredService<Settings>().Port : 0, services.GetRequiredService<FleetLead>().Waiting, Updates = services.GetRequiredService<Rollout>().State, LocalServer.Version, Servers = Cards(services, hub, context) }
        : new { IsHub = false, Phone = phone, Me = AccountPages.Me(context), Terminal = HasTerminal(services, phone, context), Id = "", Port = 0, Waiting = 0, Updates = (RolloutState?)null, LocalServer.Version, Servers = new List<object> { Card(Hub.Local, true, DateTimeOffset.UtcNow, true, services.GetRequiredService<LocalServer>().Summary()) } });

    private static bool HasTerminal(IServiceProvider services, string phone, HttpContext context) => phone.Length == 0 && Rights.May(context.User, Role.Administrator) && services.GetRequiredService<Settings>().Terminal.Enabled;

    /// <summary>The groups are notes of the team, so clients do not see them.</summary>
    private static List<object> Cards(IServiceProvider services, Hub hub, HttpContext context)
    {
        // The overview shows problems and numbers too, so it counts as looking.
        if (hub.IsForCustomers)
            foreach (var member in Reach.Members(services, hub, context.User).Where(m => !hub.IsClosed(m.Name))) services.GetService<ClientLog>()?.TeamLooks(member.Name, context.User);
        return [.. Reach.Members(services, hub, context.User).Select(m => !Reach.IsClient(context.User) && hub.IsTheirs(m.Name) && hub.IsClosed(m.Name) ? Closed(services, hub, m) : Card(Reach.IsClient(context.User) ? hub.LabelOf(m.Name) : m.Name, m.IsOnline, m.LastSeen, m.IsManaged, Reach.IsClient(context.User) && m.Summary is { } summary ? summary with { Tokens = null } : m.Summary, m.Problem, m.Outside, Reach.IsClient(context.User) ? "" : hub.GroupOf(m.Name), Reach.IsClient(context.User) ? null : services.GetService<ClientBook>()?.Find(hub.ClientOf(m.Name))))];
    }

    /// <summary>All that the team learns of a server into which it may not look: whose it is, whether it is there, and whether its Quibbon is old.</summary>
    private static object Closed(IServiceProvider services, Hub hub, Member member) => new
    {
        IsClosed = true, member.Name, Group = hub.GroupOf(member.Name), Online = member.IsOnline, member.LastSeen, Managed = false, Signs = member.NeedsOwner, member.Summary?.Version,
        Client = services.GetService<ClientBook>()?.Find(hub.ClientOf(member.Name)) is { } client ? new { client.Id, client.Name } : null, Outside = Array.Empty<object>(), Problems = Array.Empty<object>(), Open = 0, Waiting = 0,
    };

    internal static IResult Answer(ServerResponse response) => response.Json.Length > 0 ? TypedResults.Content(response.Json, "application/json", Encoding.UTF8, response.Status)
        : response.Message.Length > 0 ? TypedResults.Json(new { response.Message }, IncidentStore.Json, statusCode: response.Status)
        : TypedResults.StatusCode(response.Status);

    private static void MapStatus(RouteGroupBuilder api, StatusPages pages, Settings settings)
    {
        // Customers cannot reach the address of the dashboard, but often that of the phones.
        var address = settings.Phone is { Enabled: true, Public: true } ? settings.Phone.Url.TrimEnd('/') : "";
        api.MapGet("/status", () => Json(new { Address = address, pages.Pages, Choices = pages.Choices.Select(c => new { c.Server, c.Site }) }));
        api.MapPost("/status", IResult (NewPage page) => Put("", page));
        api.MapPost("/status/{id}", IResult (string id, NewPage page) => Put(id, page));
        api.MapPost("/status/{id}/remove", IResult (string id, Message _) => pages.Remove(id) ? TypedResults.NoContent() : TypedResults.NotFound());

        IResult Put(string id, NewPage page)
        {
            try
            {
                return Json(new { Id = pages.Put(id, page.Title, page.Note, page.Sites) });
            }
            catch (RejectedException e)
            {
                return TypedResults.Json(new { e.Message }, IncidentStore.Json, statusCode: 400);
            }
        }
    }

    private static void MapWeekly(RouteGroupBuilder api, Weekly weekly)
    {
        api.MapGet("/week/plan", () => Json(weekly.Plan));
        api.MapGet("/week", async (IHostApplicationLifetime lifetime) => Json(await weekly.LookAsync(lifetime.ApplicationStopping)));
        api.MapPost("/week/plan", IResult (NewPlan plan) =>
        {
            try
            {
                weekly.Change(new WeeklyPlan(plan.IsOn, AutomationSchedule.ParseDay(plan.Day ?? "") ?? throw new RejectedException("This is not a day of the week."), plan.At ?? ""));
                return TypedResults.NoContent();
            }
            catch (RejectedException e)
            {
                return TypedResults.Json(new { e.Message }, IncidentStore.Json, statusCode: 400);
            }
        });
        // Reading the body as JSON makes sure that another website cannot send it with a plain form.
        api.MapPost("/week/send", async (Message _, IHostApplicationLifetime lifetime) =>
        {
            await weekly.SendAsync(lifetime.ApplicationStopping);
            return TypedResults.NoContent();
        }).Needs(Role.Operator);
    }

    private static void MapHub(RouteGroupBuilder api, Hub hub, Rollout updates)
    {
        api.MapPost("/hub/servers", IResult (NewServer added) => hub.Add(added.Name, added.Line) is { } message ? TypedResults.Conflict(new { message }) : TypedResults.NoContent());
        api.MapPost("/hub/servers/{name}/remove", IResult (string name, HttpContext context) =>
        {
            var (client, label) = (hub.ClientOf(name), hub.LabelOf(name));
            if (!hub.Remove(name)) return TypedResults.NotFound();
            AccountPages.LogRemoved(context, client, label);
            return TypedResults.NoContent();
        });
        api.MapPost("/hub/servers/{name}/group", IResult (string name, Message group) => hub.SetGroup(name, group.Text ?? "") ? TypedResults.NoContent() : TypedResults.NotFound());
        api.MapPost("/hub/updates/look", async (IHostApplicationLifetime lifetime) =>
        {
            var (id, offers) = await updates.PlanAsync(lifetime.ApplicationStopping);
            return Json(new { Plan = id, Servers = offers });
        });
        api.MapPost("/hub/updates/start", IResult (StartUpdates wanted) => updates.Start(wanted.Plan ?? "", wanted.Servers ?? []) is { } message ? TypedResults.Conflict(new { message }) : TypedResults.NoContent());
        api.MapPost("/hub/updates/stop", IResult () => updates.Stop() ? TypedResults.NoContent() : TypedResults.Conflict());
    }

    /// <summary>A slash is the only character that stays encoded in a route.</summary>
    internal static string FromRoute(HttpContext context, string name) => ((string)context.Request.RouteValues[name]!).Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Forwards one kind of request to the server in the route, if the person reaches it.</summary>
    /// <param name="read">Makes the request from the values in the route and the text in the body.</param>
    private static void MapCall(Func<string, Delegate, RouteHandlerBuilder> map, string pattern, Func<Func<string, string>, string, ServerRequest> read) =>
        map(pattern, async Task<IResult> (string server, HttpContext context, IServiceProvider services, IHostApplicationLifetime lifetime) =>
        {
            if (Reach.WhyNot(services, context.User, server, read(_ => "", "").Operation) is { } reason) return TypedResults.Json(new { Message = reason }, IncidentStore.Json, statusCode: 403);
            if (Reach.Find(services, context.User, server) is not { } target) return TypedResults.NotFound();
            context.RequestServices.GetService<ClientLog>()?.TeamLooks(server, context.User);

            // Reading it as JSON also makes sure that another website cannot send it with a plain form.
            var message = HttpMethods.IsPost(context.Request.Method) ? await context.Request.ReadFromJsonAsync<Message>(context.RequestAborted) : null;
            var request = read(name => FromRoute(context, name), message?.Text ?? "") with { By = context.User.Identity!.Name! };
            if (server == Hub.All && request.Operation == ServerOperation.Ask) request = request with { Name = message?.Client ?? "" };
            if (request.Operation == ServerOperation.Approve && !Rights.May(context.User, Role.Administrator))
            {
                if (await ActionOfAsync(target, request.Name, request.Proposal, context.RequestAborted) is not { } action) return TypedResults.Conflict();
                if (!Rights.May(context.User, Rights.ForApproving(action))) return TypedResults.Json(new { Message = "The AI wrote this command, so only an administrator may approve it." }, IncidentStore.Json, statusCode: 403);
            }

            // Not tied to the request: closing the browser must not interrupt an action halfway.
            var response = await target.CallAsync(request, lifetime.ApplicationStopping);
            if (request.Operation == ServerOperation.Incident && context.RequestServices.GetService<ClientDecisions>() is { } decisions) response = decisions.Mark(context, server, response);
            return Answer(Reach.IsClient(context.User) ? WithoutTokens(response) : response);
        }).Needs(Rights.For(read(_ => "", "").Operation)).ForClients();

    /// <summary>Clients see which share of their AI is used, and not how much that is.</summary>
    internal static ServerResponse WithoutTokens(ServerResponse response)
    {
        if (!response.Json.Contains("\"tokens\"", StringComparison.Ordinal)) return response;
        try
        {
            if (JsonNode.Parse(response.Json) is not JsonObject answer || !answer.Remove("tokens")) return response;
            return response with { Json = answer.ToJsonString(IncidentStore.Json) };
        }
        catch (JsonException)
        {
            // An answer that is no JSON is not shown to anybody either.
            return new ServerResponse(StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>The action of a proposal that waits, or null.</summary>
    internal static async Task<string?> ActionOfAsync(IServer target, string incident, string proposal, CancellationToken cancellation)
    {
        var response = await target.CallAsync(new ServerRequest(ServerOperation.Incident, incident), cancellation);
        if (response.Status != StatusCodes.Status200OK) return null;
        try
        {
            return JsonSerializer.Deserialize<Incident>(response.Json, IncidentStore.Json)?.Proposals.FirstOrDefault(p => p.Id == proposal && p.State == ProposalState.Pending)?.Action;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object Card(string name, bool online, DateTimeOffset lastSeen, bool managed, ServerSummary? summary, string problem = "", IReadOnlyList<OutsideStatus>? outside = null, string group = "", Client? client = null) => new
    {
        Outside = outside ?? [],
        UpdateNotice = summary?.UpdateNotice ?? "",
        name, group, online, lastSeen, managed, problem,
        // Whether it wants a signature for each change.
        Signs = summary?.NeedsOwner == true && name != Hub.Local,
        Client = client is null ? null : new { client.Id, client.Name },
        summary?.Version, summary?.Machine, summary?.System, summary?.DryRun, summary?.Cpu, summary?.Memory, summary?.FullestDisk,
        summary?.Os, summary?.UpSince, summary?.DiskFree, summary?.NetworkIn, summary?.NetworkOut, summary?.Trend, summary?.Tokens, summary?.Identified,
        Problems = summary?.Open.Select(i => new { i.Id, i.Title, i.State, i.IsSilent, i.IsCollected, i.CanBeSilent, i.OpenedAt, i.IdentifiedBy, i.MayEndSoon, i.Topic }) ?? [],
        Open = summary?.Open.Count ?? 0,
        Waiting = summary?.Open.Count(i => i is { IsSilent: false, State: IncidentState.WaitingForApproval or IncidentState.NeedsYou }) ?? 0,
    };

    private static JsonHttpResult<T> Json<T>(T value) => TypedResults.Json(value, IncidentStore.Json);

    /// <summary>What every page of Quibbon looks like.</summary>
    internal static void MapLook(WebApplication app)
    {
        MapFile(app, "/icon.svg", "icon.svg", "image/svg+xml");
        MapFile(app, "/app.css", "app.css", "text/css; charset=utf-8");
        MapFile(app, "/inter-latin-wght-normal.woff2", "inter-latin-wght-normal.woff2", "font/woff2", headers: response => response.Headers.CacheControl = "max-age=604800");
    }

    /// <param name="change">Changes the text of the file before it is served.</param>
    internal static void MapFile(WebApplication app, string route, string name, string type, Func<string, string>? change = null, Action<HttpResponse>? headers = null)
    {
        using var stream = typeof(Dashboard).Assembly.GetManifestResourceStream($"wwwroot/{name}") ?? throw new InvalidOperationException($"{name} is not compiled in.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        // The name that people see is only written down once.
        var content = type.StartsWith("text/html", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(copy.ToArray()).Replace("{product}", Product, StringComparison.Ordinal).Replace("{source}", Source, StringComparison.Ordinal)) : copy.ToArray();
        if (change is not null) content = Encoding.UTF8.GetBytes(change(Encoding.UTF8.GetString(content)));
        // Many people reach a server through a slow line, and text becomes a third as large. The same for everybody, so its size tells nothing.
        var small = type.StartsWith("text/", StringComparison.Ordinal) ? Compress(content) : null;
        app.MapGet(route, (HttpContext context) =>
        {
            headers?.Invoke(context.Response);
            if (small is null) return TypedResults.Bytes(content, type);
            context.Response.Headers.Vary = "Accept-Encoding";
            if (!context.Request.GetTypedHeaders().AcceptEncoding.Any(e => e.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && e.Quality != 0)) return TypedResults.Bytes(content, type);
            context.Response.Headers.ContentEncoding = "gzip";
            return TypedResults.Bytes(small, type);
        });
    }

    private static byte[] Compress(byte[] content)
    {
        using var small = new MemoryStream();
        using (var gzip = new GZipStream(small, CompressionLevel.SmallestSize)) gzip.Write(content);
        return small.ToArray();
    }
}
