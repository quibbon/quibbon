using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Tests;

/// <summary>A hub with the servers of two clients, a server of the team and its own. Nobody of a client may learn of the others.</summary>
public partial class FleetTests
{
    private const string Miller = "Miller Bikes", Jones = "Jones Law";

    /// <summary>Puts a server on the hub as if it were connected.</summary>
    private FakeServices Connect(Hub hub, string name, string service, string access = "manage")
    {
        var restart = Args.Of(("service", service));
        var (server, services, _) = Machine(name, service, access, new Proposal("p1", "restart_service", restart, "r", $"Restart the service {service}, or start it if it is stopped.", ""));
        Assert.That(hub.Add(name, Key(name).Id), Is.Null);
        hub.Put(new Member(name, server, Peer.Parse(Key(name).Id)) { Summary = server.Summary(), LastSeen = _clock.Now });
        return services;
    }

    private async Task<(string Url, Hub Hub, Client Miller, Client Jones)> ServeClientsAsync()
    {
        _announced.Texts.Clear();
        var (local, _, _) = Machine("local", "hub-secret", "manage");
        var hub = NewHub(local);
        Connect(hub, "bikes", "bikes-shop");
        Connect(hub, "law", "law-files");
        Connect(hub, "ours", "ours-only");
        var (miller, jones) = (Clients.Add(Miller), Clients.Add(Jones));
        Assert.That((hub.SetClient("bikes", miller), hub.SetClient("law", jones)), Is.EqualTo((true, true)));
        hub.SetGroup("bikes", "pays late");
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        store.Add(new Incident("f1", null, "Which client is slow?", _clock.Now, "x") { State = IncidentState.NeedsYou });
        return (await ServeAsync(hub, local, new FleetLead(hub, store, FleetLead.CreateDesk(hub, store, new ScriptedModel(), new LlmSettings(), [], _clock), "none")), hub, miller, jones);
    }

    private async Task<HttpClient> SignInAsync(string url, string name, Client client)
    {
        await Accounts.JoinAsync(Accounts.Add(name, Role.Viewer, client.Id).Code, Password, default);
        var http = new HttpClient { BaseAddress = new Uri(url) };
        Assert.That(await PostAsync(http, "/api/login", new { name, password = Password }), Is.EqualTo(HttpStatusCode.NoContent));
        return http;
    }

    private static async Task<JsonNode> ReadAsync(HttpClient http, string path) => (await http.GetFromJsonAsync<JsonNode>(path))!;

    [Test]
    public async Task A_client_sees_only_its_own_servers()
    {
        var (url, hub, miller, jones) = await ServeClientsAsync();
        using var mia = await SignInAsync(url, "mia", miller);
        using var jo = await SignInAsync(url, "jo", jones);
        using var vera = await SignInAsync(url, "vera", Role.Viewer);
        static string[] Names(JsonNode answer) => [.. answer["servers"]!.AsArray().Select(s => (string)s!["name"]!)];

        var seen = await ReadAsync(mia, "/api/servers");
        Assert.That(Names(seen), Is.EqualTo(new[] { "bikes" }));
        Assert.That(Names(await ReadAsync(jo, "/api/servers")), Is.EqualTo(new[] { "law" }));
        Assert.That(Names(await ReadAsync(vera, "/api/servers")), Is.EqualTo(new[] { "local", "bikes", "law", "ours" }));
        Assert.That(((string)seen["id"]!, (int)seen["port"]!, (int)seen["waiting"]!, (bool)seen["me"]!["isClient"]!, (string)seen["me"]!["client"]!), Is.EqualTo(("", 0, 0, true, Miller)));
        foreach (var secret in new[] { "law", "ours", "pays late", Jones, Key("hub").Id, "hub-secret" }) Assert.That(seen.ToJsonString(), Does.Not.Contain(secret));

        Assert.That(await mia.GetStringAsync("/api/servers/bikes/incidents/i1"), Does.Contain("bikes-shop"));
        Assert.That(await GetAsync(mia, "/api/servers/bikes/state"), Is.EqualTo(HttpStatusCode.OK));

        // At once, in the same browser.
        Assert.That(hub.SetClient("bikes", null), Is.True);
        Assert.That((Names(await ReadAsync(mia, "/api/servers")).Length, await GetAsync(mia, "/api/servers/bikes/state")), Is.EqualTo((0, HttpStatusCode.NotFound)));
        Accounts.Remove(Accounts.FindByName("mia")!.Id);
        Assert.That(await GetAsync(mia, "/api/servers"), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>All routes, tried one by one, so that a new one cannot be forgotten.</summary>
    [Test]
    public async Task A_client_gets_the_same_answer_for_a_server_of_somebody_else_as_for_none()
    {
        var (url, _, miller, _) = await ServeClientsAsync();
        using var mia = await SignInAsync(url, "mia", miller);
        var routes = _running.OfType<WebApplication>().Single().Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/", StringComparison.Ordinal)).SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Select(m => (Method: m, Route: "/" + e.RoutePattern.RawText!.Trim('/')))).ToList();
        string[] open = ["/api/login", "/api/invited", "/api/join", "/api/where/{id}"], own = ["/api/me", "/api/me/password", "/api/me/log", "/api/logout", "/api/servers"];
        var ofServers = routes.Where(r => r.Route.StartsWith("/api/servers/{server}/", StringComparison.Ordinal)).ToList();
        Assert.That(ofServers, Has.Count.GreaterThan(30));

        async Task<(HttpStatusCode Status, string Text)> TryAsync(string method, string path)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = method == "GET" ? null : JsonContent.Create(new { text = "law-files" }) };
            using var response = await mia.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        static string Fill(string route, string server) => System.Text.RegularExpressions.Regex.Replace(route.Replace("{server}", server, StringComparison.Ordinal).Replace("incidents/{id}", "incidents/i1", StringComparison.Ordinal).Replace("{proposal}", "p1", StringComparison.Ordinal), @"\{[^}]+\}", "law");
        foreach (var (method, route) in ofServers)
        {
            var none = await TryAsync(method, Fill(route, "nowhere"));
            Assert.That(none.Status, Is.EqualTo(HttpStatusCode.NotFound).Or.EqualTo(HttpStatusCode.Forbidden), $"{method} {route}");
            foreach (var server in new[] { "law", "ours", "local", "fleet", "LAW", "%6Caw" }) Assert.That(await TryAsync(method, Fill(route, server)), Is.EqualTo(none), $"{method} {route} on {server}");
        }

        // What is about the whole hub is closed, also when it only looks, and also when somebody forgets to think of clients.
        foreach (var (method, route) in routes.Except(ofServers).Where(r => !open.Contains(r.Route) && !own.Contains(r.Route)))
            Assert.That((await TryAsync(method, Fill(route, ""))).Status, Is.EqualTo(HttpStatusCode.Forbidden), $"{method} {route}");
    }

    [Test]
    public async Task A_client_changes_nothing_not_even_on_its_own_server()
    {
        var (url, _, miller, _) = await ServeClientsAsync();
        using var mia = await SignInAsync(url, "mia", miller);
        Assert.That(await PostAsync(mia, "/api/servers/bikes/incidents/i1/proposals/p1/approve"), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await PostAsync(mia, "/api/servers/bikes/incidents", new { text = "What do the other servers do?" }), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await PostAsync(mia, "/api/servers/bikes/actions/restart_service/mode", new { text = "auto" }), Is.EqualTo(HttpStatusCode.Forbidden));
        var id = Accounts.FindByName("mia")!.Id;
        foreach (var role in new[] { Role.Operator, Role.Administrator }) Assert.Throws<RejectedException>(() => Accounts.SetRole(id, role));
        Assert.Throws<RejectedException>(() => Accounts.Add("max", Role.Administrator, miller.Id));
    }

    [Test]
    public async Task An_administrator_gives_servers_and_people_to_a_client()
    {
        var (url, hub, miller, jones) = await ServeClientsAsync();
        using var owner = await SignInWithTokenAsync(url);
        using var worker = await SignInAsync(url, "otto", Role.Operator);
        foreach (var path in new[] { "/api/clients", $"/api/clients/{miller.Id}/name", $"/api/clients/{miller.Id}/remove", "/api/hub/servers/ours/client" }) Assert.That(await PostAsync(worker, path, new { name = "x", client = "" }), Is.EqualTo(HttpStatusCode.Forbidden), path);

        var smith = (await (await owner.PostAsJsonAsync("/api/clients", new { name = " Smith " })).Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.That(await PostAsync(owner, "/api/clients", new { name = "smith" }), Is.EqualTo(HttpStatusCode.BadRequest), "twice");
        Assert.That(await PostAsync(owner, "/api/hub/servers/ours/client", new { client = (string)smith["id"]! }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await PostAsync(owner, "/api/hub/servers/ours/client", new { client = "0123" }), Is.EqualTo(HttpStatusCode.BadRequest), "an unknown client");
        Assert.That(await PostAsync(owner, "/api/hub/servers/ours/client", new { client = jones.Id }), Is.EqualTo(HttpStatusCode.BadRequest), "straight from one client to another");
        Assert.That(await PostAsync(owner, "/api/hub/servers/local/client", new { client = jones.Id }), Is.EqualTo(HttpStatusCode.NotFound), "the hub itself");
        Assert.That(hub.ClientOf("ours"), Is.EqualTo((string)smith["id"]!));

        // An unknown client must not make somebody of the team.
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "sam", role = "viewer", client = "0123" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "sam", role = "operator", client = (string)smith["id"]! }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "sam", role = "viewer", client = (string)smith["id"]! }), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(Accounts.FindByName("sam")!.Client, Is.EqualTo((string)smith["id"]!));

        var remove = $"/api/clients/{(string)smith["id"]!}/remove";
        Assert.That(await PostAsync(owner, remove), Is.EqualTo(HttpStatusCode.Conflict), "with people and servers");
        await PostAsync(owner, "/api/hub/servers/ours/client", new { client = "" });
        Accounts.Remove(Accounts.FindByName("sam")!.Id);
        Assert.That(await PostAsync(owner, remove), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(string.Join('\n', _announced.Texts), Does.Contain("gave ours to the client Smith, whose people see it now").And.Contain("took ours away from the client Smith").And.Contain("added the account sam, as a viewer of the client Smith"));
    }

    [Test]
    public async Task A_client_gets_no_more_servers_than_it_may_have()
    {
        var (url, hub, miller, _) = await ServeClientsAsync();
        using var owner = await SignInWithTokenAsync(url);
        Connect(hub, "shop2", "web");
        async Task<JsonNode> LimitAsync(int? servers) => (await (await owner.PostAsJsonAsync($"/api/clients/{miller.Id}/limits", new { mostServers = servers, monthlyAi = (long?)null })).Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.That((string)(await LimitAsync(1))["warning"]!, Is.Empty);

        var refused = await owner.PostAsJsonAsync("/api/hub/servers/shop2/client", new { client = miller.Id });
        Assert.That((refused.StatusCode, (string)(await refused.Content.ReadFromJsonAsync<JsonNode>())!["message"]!), Is.EqualTo((HttpStatusCode.BadRequest, "Miller Bikes may have 1 server at most, and has 1. shop2 was not added. Raise the number, or take another server away first.")));
        Assert.That(hub.ClientOf("shop2"), Is.Empty);
        // The one that it has is no new one.
        Assert.That(await PostAsync(owner, "/api/hub/servers/bikes/client", new { client = miller.Id }), Is.EqualTo(HttpStatusCode.NoContent));

        Assert.That((string)(await LimitAsync(2))["warning"]!, Is.Empty);
        Assert.That(await PostAsync(owner, "/api/hub/servers/shop2/client", new { client = miller.Id }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((string)(await LimitAsync(1))["warning"]!, Is.EqualTo("Miller Bikes has 2 servers, which is more than 1. It keeps them all, and gets no further one."));
        Assert.That(hub.MembersOf(miller.Id), Has.Count.EqualTo(2));
        Assert.That(await PostAsync(owner, $"/api/clients/{miller.Id}/limits", new { mostServers = -1 }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(owner, "/api/clients/0123/limits", new { mostServers = 1 }), Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((new ClientBook(ClientsPath, _clock).Find(miller.Id)!.MostServers, AuditText.Contains("client_limits", StringComparison.Ordinal)), Is.EqualTo(((int?)1, true)));
    }

    [Test]
    public void Two_servers_at_the_same_time_are_not_both_the_last_one()
    {
        var hub = NewHub();
        var names = Enumerable.Range(0, 24).Select(i => $"web{i}").ToList();
        foreach (var name in names) Connect(hub, name, "web");
        var miller = Clients.SetLimits(Clients.Add(Miller).Id, 5, null)!;
        var refused = 0;
        Parallel.ForEach(names, new ParallelOptions { MaxDegreeOfParallelism = 12 }, name =>
        {
            try
            {
                hub.SetClient(name, miller);
            }
            catch (RejectedException)
            {
                Interlocked.Increment(ref refused);
            }
        });
        Assert.That((hub.MembersOf(miller.Id).Count, refused), Is.EqualTo((5, 19)));
    }

    /// <summary>On the dashboard too, where somebody of a client can sign in when there is no address of their own.</summary>
    [Test]
    public async Task After_the_last_day_a_client_sees_no_servers()
    {
        var (url, hub, miller, jones) = await ServeClientsAsync();
        using var owner = await SignInWithTokenAsync(url);
        using var mia = await SignInAsync(url, "mia", miller);
        using var jo = await SignInAsync(url, "jo", jones);
        async Task<string> SetAsync(string? day) => (string)(await (await owner.PostAsJsonAsync($"/api/clients/{miller.Id}/limits", new { lastDay = day })).Content.ReadFromJsonAsync<JsonNode>())!["warning"]!;
        async Task<int> CountAsync(HttpClient who) => (await ReadAsync(who, "/api/servers"))["servers"]!.AsArray().Count;
        var today = Clients.Today;
        Assert.That((await SetAsync($"{today:yyyy-MM-dd}"), await CountAsync(mia)), Is.EqualTo(("", 1)));
        Assert.That((await SetAsync($"{today.AddDays(-1):yyyy-MM-dd}"), await CountAsync(mia), await CountAsync(jo)), Is.EqualTo(("The last day is over, so this client has no access now.", 0, 1)));
        Assert.That((await mia.GetAsync("/api/servers/bikes/state")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((hub.MembersOf(miller.Id).Count, await SetAsync(null), await CountAsync(mia)), Is.EqualTo((1, "", 1)));
        Assert.That(await PostAsync(owner, $"/api/clients/{miller.Id}/limits", new { lastDay = "1970-01-01" }), Is.EqualTo(HttpStatusCode.BadRequest));
    }

    /// <summary>A share and a day, and never how much it is.</summary>
    [Test]
    public async Task A_client_sees_a_share_of_its_AI_and_no_tokens()
    {
        var (url, hub, miller, jones) = await ServeClientsAsync();
        var bikes = hub.Find("bikes")!;
        var use = new TokenCount(7, 987_654, 321);
        bikes.Summary = bikes.Summary! with { Tokens = new(use, use, use, use, use, _clock.Now) };
        Clients.SetLimits(miller.Id, null, 1_000_000);
        Use.Settle(Use.Take(Clients.Find(miller.Id)!, 1)!, 456_789, false);
        using var owner = await SignInWithTokenAsync(url);
        using var mia = await SignInAsync(url, "mia", miller);
        using var jo = await SignInAsync(url, "jo", jones);

        var seen = await ReadAsync(mia, "/api/servers");
        Assert.That(seen["me"]!["ai"]!.ToJsonString(), Is.EqualTo("""{"percent":45,"resetsOn":"2027-01-01","isNone":false}"""));
        foreach (var secret in new[] { "987654", "456789", "1000000" }) Assert.That(seen.ToJsonString(), Does.Not.Contain(secret));
        Assert.That((await ReadAsync(jo, "/api/servers"))["me"]!["ai"], Is.Null, "no limit, and nothing of the other client");
        Assert.That((await ReadAsync(owner, "/api/servers")).ToJsonString(), Does.Contain("987654"));

        var client = (await ReadAsync(owner, "/api/accounts"))["clients"]!.AsArray().Single(c => (string)c!["id"]! == miller.Id)!;
        Assert.That(client["ai"]!.ToJsonString(), Is.EqualTo("""{"counted":456789,"answers":1,"isEstimated":false,"resetsOn":"2027-01-01","amount":1000000,"granted":0,"percent":45}"""));
        Assert.That(await PostAsync(owner, $"/api/clients/{miller.Id}/more-ai", new { amount = 500_000 }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await PostAsync(owner, $"/api/clients/{jones.Id}/more-ai", new { amount = 500_000 }), Is.EqualTo(HttpStatusCode.BadRequest), "there is nothing to add to");
        Assert.That((int)(await ReadAsync(mia, "/api/servers"))["me"]!["ai"]!["percent"]!, Is.EqualTo(30));
    }

    [Test]
    public void Clients_and_their_servers_survive_a_restart_and_a_removed_server_leaves_nothing_behind()
    {
        var hub = NewHub();
        Connect(hub, "bikes", "bikes-shop");
        var miller = Clients.Add(Miller);
        hub.SetClient("bikes", miller);
        var again = NewHub();
        Assert.That((again.ClientOf("bikes"), new ClientBook(ClientsPath, _clock).Find(miller.Id)?.Name), Is.EqualTo((miller.Id, Miller)));

        // Another server with the same name is not that of the client.
        again.Remove("bikes");
        Assert.That(again.Add("bikes", Key("other").Id), Is.Null);
        Assert.That((again.ClientOf("bikes"), again.FindOf(miller.Id, "bikes"), again.MembersOf(miller.Id).Count, again.FindOf("", "bikes")), Is.EqualTo(("", (Member?)null, 0, (Member?)null)));
    }

    [Test]
    public void An_older_version_does_not_find_the_people_of_clients()
    {
        var miller = Clients.Add(Miller);
        Accounts.Add("anna", Role.Administrator);
        Accounts.Add("mia", Role.Viewer, miller.Id);
        var path = Path.Combine(_folder.Path, "accounts.json");
        Assert.That(File.ReadAllText(path), Does.Contain("anna").And.Not.Contain("mia"));

        var ofClients = AccountBook.ClientsFileOf(path);
        using (var again = new AccountBook(path, _clock)) Assert.That((again.FindByName("mia")!.Client, again.FindByName("anna")!.Client, again.IsLost), Is.EqualTo((miller.Id, "", false)));

        // A damaged file makes nobody more than they were.
        File.WriteAllText(ofClients, File.ReadAllText(ofClients).Replace("Viewer", "Administrator", StringComparison.Ordinal));
        using (var again = new AccountBook(path, _clock)) Assert.That(again.FindByName("mia")!.Role, Is.EqualTo(Role.Viewer));
        File.WriteAllText(ofClients, File.ReadAllText(ofClients).Replace(miller.Id, "", StringComparison.Ordinal));
        using (var again = new AccountBook(path, _clock)) Assert.That(again.FindByName("mia"), Is.Null);
        File.WriteAllText(ofClients, "{");
        using (var again = new AccountBook(path, _clock)) Assert.That((again.IsLost, again.All.Count), Is.EqualTo((true, 1)));
    }

    /// <summary>The hub sends what the checks showed along with an action. Log lines of one client must not get to another that way.</summary>
    [Test]
    public async Task What_the_checks_showed_stays_with_the_client()
    {
        var hub = NewHub();
        var seen = new Dictionary<string, Spy>();
        foreach (var name in new[] { "bikes", "shop2", "law", "ours" })
        {
            Connect(hub, name, "web");
            var member = hub.Find(name)!;
            hub.Put(new Member(name, seen[name] = new Spy(member.Server), member.Peer) { Summary = member.Summary });
        }

        var (miller, jones) = (Clients.Add(Miller), Clients.Add(Jones));
        hub.SetClient("bikes", miller);
        hub.SetClient("shop2", miller);
        hub.SetClient("law", jones);
        List<string> evidence = [.. new[] { "bikes", "shop2", "law", "ours" }.Select(n => $"{FleetHarness.Origin(hub.Find(n)!)}log of {n}"),
            $"{IncidentDesk.NoSuchParameter}this is all of it.)\n{FleetHarness.Origin(hub.Find("bikes")!)}all of bikes", $"{FleetHarness.Origin(hub.Find("law")!)}{FleetHarness.Origin(hub.Find("bikes")!)}made up by law", "from an older version"];
        var harness = new FleetHarness(hub, new HubPart(hub, _ => true));
        await harness.PlanAsync("restart_service", Args.Of(("server", "bikes"), ("service", "web")), new ActionContext(evidence), default);
        await harness.PlanAsync("restart_service", Args.Of(("server", "ours"), ("service", "web")), new ActionContext(evidence), default);
        Assert.That(seen["bikes"].Evidence.Select(e => e[(e.LastIndexOf('\n') + 1)..]), Is.EqualTo(new[] { "log of bikes", "log of shop2", "all of bikes" }));
        Assert.That(seen["ours"].Evidence.Select(e => e[(e.LastIndexOf('\n') + 1)..]), Is.EqualTo(new[] { "log of ours" }));

        var preview = $"On bikes: {(await harness.PlanAsync("restart_service", Args.Of(("server", "bikes"), ("service", "web")), new ActionContext([]), default)).Preview["On bikes: ".Length..]}";
        Assert.That((await harness.ExecuteAsync("restart_service", Args.Of(("server", "bikes"), ("service", "web")), preview, new ActionContext(evidence), "anna", default)).Succeeded, Is.True);
        Assert.That(seen["bikes"].Evidence, Has.Count.EqualTo(3).And.None.Contains("law"));
    }

    private sealed class Spy(IServer server) : IServer
    {
        public List<string> Evidence { get; private set; } = [];

        public Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation)
        {
            Evidence = request.Evidence;
            return server.CallAsync(request, cancellation);
        }
    }
}
