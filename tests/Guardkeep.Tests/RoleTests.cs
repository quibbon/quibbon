using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Guardkeep.Accounts;
using Guardkeep.Actions;
using Guardkeep.Fleet;
using Guardkeep.Incidents;
using Guardkeep.Platform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Guardkeep.Tests;

/// <summary>What the roles may do over the network, on a hub with its own server.</summary>
public partial class FleetTests
{
    private const string Password = "seven green bicycles", NextPassword = "eight small teapots";
    private readonly Announcements _announced = new();

    private sealed class FakeTerminals : ITerminals
    {
        public List<string> By { get; } = [];

        public Task<ITerminal> OpenAsync(TerminalInput size, string by, CancellationToken cancellation)
        {
            By.Add(by);
            throw new RejectedException("Not in a test.");
        }
    }

    private async Task<(string Url, FakeServices Services, FakeTerminals Terminals)> ServeOneAsync()
    {
        _announced.Texts.Clear();
        var restart = Args.Of(("service", "shop"));
        var (local, services, _) = Machine("local", "shop", "manage", new Proposal("p1", "restart_service", restart, "r", "Restart the service shop, or start it if it is stopped.", ""), new Proposal("p2", "restart_service", restart, "r", "Restart the service shop, or start it if it is stopped.", ""), new Proposal("p3", AnyCommandAction.ActionName, Args.Of(("command", "id")), "r", "id", ""));
        var hub = NewHub(local);
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        var terminals = new FakeTerminals();
        return (await ServeAsync(hub, local, new FleetLead(hub, store, FleetLead.CreateDesk(hub, store, new ScriptedModel(), new LlmSettings(), [], _clock), "none"), terminals), services, terminals);
    }

    private async Task<HttpClient> SignInAsync(string url, string name, Role role)
    {
        await Accounts.JoinAsync(Accounts.Add(name, role).Code, Password, default);
        var http = new HttpClient { BaseAddress = new Uri(url) };
        Assert.That(await PostAsync(http, "/api/login", new { name, password = Password }), Is.EqualTo(HttpStatusCode.NoContent));
        return http;
    }

    private static async Task<HttpClient> SignInWithTokenAsync(string url)
    {
        var http = new HttpClient { BaseAddress = new Uri(url) };
        Assert.That(await PostAsync(http, "/api/login", new { token = DashboardToken }), Is.EqualTo(HttpStatusCode.NoContent));
        return http;
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient http, string path, object? body = null) => (await http.PostAsJsonAsync(path, body ?? new { })).StatusCode;

    private static async Task<HttpStatusCode> GetAsync(HttpClient http, string path) => (await http.GetAsync(path)).StatusCode;

    /// <summary>All routes that change something, tried one by one, so that a new one cannot be forgotten.</summary>
    [Test]
    public async Task Each_role_reaches_only_its_routes()
    {
        var (url, _, _) = await ServeOneAsync();
        var routes = _running.OfType<WebApplication>().Single().Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/", StringComparison.Ordinal)).SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Select(m => (Method: m, Route: "/" + e.RoutePattern.RawText!.Trim('/')))).ToList();
        Assert.That(routes, Has.Count.GreaterThan(40));
        string[] open = ["/api/login", "/api/invited", "/api/join", "/api/where/{id}"];
        string[] everybody = ["/api/logout", "/api/me/password"];
        // These only look, and need the body for their question.
        string[] alsoLooking = ["/api/servers/{server}/memory/search"];
        Assert.That(routes.Where(r => r.Method != "GET" && Of(r.Route, r.Method)?.Role == Role.Viewer).Select(r => r.Route), Is.EquivalentTo(everybody.Concat(alsoLooking)));
        string[] forOperators = [.. routes.Where(r => r.Method == "POST" && Of(r.Route)?.Role == Role.Operator).Select(r => r.Route)];
        string[] readByAdministrators = [.. routes.Where(r => r.Method == "GET" && Of(r.Route, "GET")?.Role == Role.Administrator).Select(r => r.Route)];
        Assert.That(forOperators, Does.Contain("/api/servers/{server}/incidents/{id}/proposals/{proposal}/approve").And.Contain("/api/week/send").And.Not.Contain("/api/accounts"));
        Assert.That(readByAdministrators, Does.Contain("/api/accounts"));

        using var stranger = new HttpClient { BaseAddress = new Uri(url) };
        using var viewer = await SignInAsync(url, "vera", Role.Viewer);
        using var worker = await SignInAsync(url, "otto", Role.Operator);
        foreach (var (method, route) in routes.Where(r => !open.Contains(r.Route) && !everybody.Contains(r.Route)))
        {
            var path = route.Replace("{server}", "nowhere", StringComparison.Ordinal);
            path = System.Text.RegularExpressions.Regex.Replace(path, @"\{[^}]+\}", "1");
            async Task<HttpStatusCode> TryAsync(HttpClient http)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = method == "GET" ? null : JsonContent.Create(new { }) };
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                return response.StatusCode;
            }

            Assert.That(await TryAsync(stranger), Is.EqualTo(HttpStatusCode.Unauthorized), $"{method} {route} for a stranger");
            var isForAll = method == "GET" ? !readByAdministrators.Contains(route) : alsoLooking.Contains(route);
            Assert.That(await TryAsync(viewer), isForAll ? Is.Not.EqualTo(HttpStatusCode.Forbidden) : Is.EqualTo(HttpStatusCode.Forbidden), $"{method} {route} for a viewer");
            Assert.That(await TryAsync(worker), isForAll || forOperators.Contains(route) ? Is.Not.EqualTo(HttpStatusCode.Forbidden) : Is.EqualTo(HttpStatusCode.Forbidden), $"{method} {route} for an operator");
        }

        Needs? Of(string route, string method = "POST") => _running.OfType<WebApplication>().Single().Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .First(e => "/" + e.RoutePattern.RawText!.Trim('/') == route && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method)).Metadata.GetMetadata<Needs>();
    }

    [Test]
    public async Task An_operator_approves_a_fix_but_not_a_command_that_the_AI_wrote()
    {
        var (url, services, _) = await ServeOneAsync();
        const string Proposals = "/api/servers/local/incidents/i1/proposals";
        using var viewer = await SignInAsync(url, "vera", Role.Viewer);
        using var worker = await SignInAsync(url, "otto", Role.Operator);
        Assert.That(await PostAsync(viewer, $"{Proposals}/p1/approve"), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(services.Restarted, Is.Empty);

        Assert.That(await PostAsync(worker, $"{Proposals}/p1/approve"), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(services.Restarted, Is.EqualTo(new[] { "shop" }));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "local", "audit.jsonl")), Does.Contain("otto"));
        Assert.That(await PostAsync(worker, $"{Proposals}/p3/approve"), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await PostAsync(worker, $"{Proposals}/p9/approve"), Is.EqualTo(HttpStatusCode.Conflict));

        // The same person, a moment later, in the same browser.
        Accounts.SetRole(Accounts.FindByName("otto")!.Id, Role.Viewer);
        Assert.That(await PostAsync(worker, $"{Proposals}/p2/approve"), Is.EqualTo(HttpStatusCode.Forbidden));
        Accounts.Remove(Accounts.FindByName("otto")!.Id);
        Assert.That(await GetAsync(worker, "/api/servers"), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "requests.jsonl")), Does.Contain("\"by\":\"otto\""));
    }

    [Test]
    public async Task An_administrator_invites_a_person_who_then_signs_in()
    {
        var (url, _, _) = await ServeOneAsync();
        using var owner = await SignInWithTokenAsync(url);
        Assert.That(await owner.GetStringAsync("/api/me"), Does.Contain("\"dashboard\"").And.Contain("\"hasAccount\":false"));
        var added = (await (await owner.PostAsJsonAsync("/api/accounts", new { name = "anna", role = "administrator" })).Content.ReadFromJsonAsync<JsonNode>())!;
        var (id, code) = ((string)added["id"]!, (string)added["code"]!);
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "ben", role = "king" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "dashboard", role = "viewer" }), Is.EqualTo(HttpStatusCode.BadRequest));

        using var anna = new HttpClient { BaseAddress = new Uri(url) };
        Assert.That(await (await anna.PostAsJsonAsync("/api/invited", new { code })).Content.ReadAsStringAsync(), Does.Contain("anna"));
        Assert.That(await PostAsync(anna, "/api/join", new { code, password = "short" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(anna, "/api/join", new { code, password = Password }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await PostAsync(anna, "/api/join", new { code, password = Password }), Is.EqualTo(HttpStatusCode.NotFound));

        var list = await anna.GetStringAsync("/api/accounts");
        Assert.That(list, Does.Contain("\"isMe\":true").And.Not.Contain("stamp").And.Not.Contain("AQAAAA"), "nothing secret");
        foreach (var path in new[] { "role", "code", "remove" }) Assert.That(await PostAsync(anna, $"/api/accounts/{id}/{path}", new { role = "viewer" }), Is.EqualTo(HttpStatusCode.Conflict), "her own account");

        // A new password ends the other browsers, but not this one.
        using var second = new HttpClient { BaseAddress = new Uri(url) };
        await PostAsync(second, "/api/login", new { name = "anna", password = Password });
        Assert.That(await PostAsync(anna, "/api/me/password", new { old = "wrong", password = NextPassword }), Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(await PostAsync(anna, "/api/me/password", new { old = Password, password = NextPassword }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await GetAsync(anna, "/api/servers"), await GetAsync(second, "/api/servers")), Is.EqualTo((HttpStatusCode.OK, HttpStatusCode.Unauthorized)));
        Assert.That(await PostAsync(owner, "/api/me/password", new { old = DashboardToken, password = NextPassword }), Is.EqualTo(HttpStatusCode.Conflict));

        Assert.That(await PostAsync(owner, $"/api/accounts/{id}/code"), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await GetAsync(anna, "/api/servers"), Is.EqualTo(HttpStatusCode.Unauthorized), "after a new code");
        Assert.That(string.Join('\n', _announced.Texts), Does.Contain("added the account anna, as an administrator").And.Contain("anna chose a password").And.Contain("made a new code for anna"));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "requests.jsonl")), Does.Contain("account_added").And.Contain("password_chosen").And.Not.Contain(code));
    }

    [Test]
    public async Task Who_was_signed_in_before_the_update_stays_and_a_new_token_ends_the_sign_ins()
    {
        var (url, _, _) = await ServeOneAsync();
        var format = _running.OfType<WebApplication>().Single().Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme).TicketDataFormat;
        string Cookie(params Claim[] claims) => format.Protect(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)), new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1), IsPersistent = true }, CookieAuthenticationDefaults.AuthenticationScheme));
        async Task<HttpResponseMessage> TryAsync(string cookie, string path = "/api/accounts")
        {
            using var http = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(url) };
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Cookie", $"guardkeep-{Key("hub").Id[..8]}={cookie}");
            return await http.SendAsync(request);
        }

        // As versions without accounts made it: only the name.
        var old = await TryAsync(Cookie(new Claim(ClaimTypes.Name, "dashboard")));
        Assert.That(old.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var renewed = old.Headers.GetValues("Set-Cookie").Single().Split(';')[0].Split('=', 2)[1];
        var after = await TryAsync(renewed);
        Assert.That((after.StatusCode, after.Headers.Contains("Set-Cookie")), Is.EqualTo((HttpStatusCode.OK, false)), "the new one has the mark of the token");

        // Older versions would let an account do everything, so they must not be able to read its sign-in.
        var before = new TicketDataFormat(_running.OfType<WebApplication>().Single().Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", CookieAuthenticationDefaults.AuthenticationScheme, "v2"));
        Assert.That(before.Unprotect(renewed), Is.Null);
        string Older(params Claim[] claims) => before.Protect(format.Unprotect(Cookie(claims))!);
        Assert.That((await TryAsync(Older(new Claim(ClaimTypes.Name, "dashboard")))).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await TryAsync(Older(new Claim(ClaimTypes.Name, "phone x")))).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        Assert.That((await TryAsync(Cookie(new Claim(ClaimTypes.Name, "dashboard"), new Claim("token", "0123456789abcdef")))).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "of another token");
        Assert.That((await TryAsync(Cookie(new Claim(ClaimTypes.Name, "anna"), new Claim(ClaimTypes.Role, "Administrator")))).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "of nobody");
    }

    [Test]
    public async Task The_terminal_asks_an_administrator_for_the_password_again()
    {
        var (url, _, terminals) = await ServeOneAsync();
        using var worker = await SignInAsync(url, "otto", Role.Operator);
        using var anna = await SignInAsync(url, "anna", Role.Administrator);
        using var owner = await SignInWithTokenAsync(url);
        Assert.That((await worker.GetStringAsync("/api/servers")).Contains("\"terminal\":true", StringComparison.Ordinal), Is.False);
        Assert.That(await PostAsync(worker, "/api/terminal", new { token = Password, rows = 24, columns = 80 }), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await PostAsync(anna, "/api/terminal", new { token = DashboardToken, rows = 24, columns = 80 }), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(terminals.By, Is.Empty);
        await PostAsync(anna, "/api/terminal", new { token = Password, rows = 24, columns = 80 });
        await PostAsync(owner, "/api/terminal", new { token = DashboardToken, rows = 24, columns = 80 });
        Assert.That(terminals.By, Is.EqualTo(new[] { "anna", "dashboard" }));
    }
}
