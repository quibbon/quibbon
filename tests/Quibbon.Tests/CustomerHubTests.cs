using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Updates;

namespace Quibbon.Tests;

/// <summary>On a hub for customers, the people who run it look only while a customer allows it, and change nothing.</summary>
public partial class FleetTests
{
    private async Task<(Care Care, HttpClient Team)> OpenForCustomersAsync()
    {
        var care = await OpenForTeamsAsync();
        care.Hub.LetsTeamLook = Clients.LetsTeamLook;
        var team = new HttpClient { BaseAddress = new Uri(care.Dashboard) };
        Assert.That(await PostAsync(team, "/api/login", new { token = DashboardToken }), Is.EqualTo(HttpStatusCode.NoContent));
        return (care, team);
    }

    private static async Task<JsonNode> CardOfAsync(HttpClient team, string name) => (await ReadAsync(team, "/api/servers"))["servers"]!.AsArray().Single(s => (string)s!["name"]! == name)!;

    [Test]
    public async Task The_team_looks_into_the_servers_of_a_customer_only_while_an_owner_allows_it()
    {
        var (care, team) = await OpenForCustomersAsync();
        using var _ = team;
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        const string Bikes = "/api/servers/bikes";

        // Closed: that it is there, and nothing of what it says.
        var card = await CardOfAsync(team, "bikes");
        Assert.That(((bool)card["isClosed"]!, (bool)card["online"]!, (string)card["client"]!["name"]!), Is.EqualTo((true, true, Miller)));
        Assert.That(card.ToJsonString(), Does.Not.Contain("bikes-shop"));
        Assert.That(card["cpu"], Is.Null);
        foreach (var path in new[] { "/state", "/incidents/i1", "/trends", "/timeline" }) Assert.That(await GetAsync(team, Bikes + path), Is.EqualTo(HttpStatusCode.Forbidden), path);
        Assert.That(await GetAsync(team, $"/api/clients/{care.Miller.Id}/log"), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await LookAsync(mia, "/api/servers")).ToJsonString(), Does.Contain("bikes"));

        // Only an owner of this customer, with a passkey, and not for ever.
        using var max = await JoinTeamAsync(care, "max", care.Miller, "approve");
        Assert.That((await ChangeAsync(max, "look", "7")).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await ChangeAsync(mia, "look", "7", signer: max)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        foreach (var days in new[] { "31", "-1", "x", "" }) Assert.That((await ChangeAsync(mia, "look", days)).Status, Is.EqualTo(HttpStatusCode.BadRequest), days);
        Assert.That(await GetAsync(team, Bikes + "/state"), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await TeamAsync(mia))["team"]!["looksUntil"], Is.Null);

        Assert.That((await ChangeAsync(mia, "look", "7")).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((DateTimeOffset)(await TeamAsync(mia))["team"]!["looksUntil"]!, Is.EqualTo(_clock.Now.AddDays(7)));
        Assert.That((await LookAsync(mia, "/api/me/log")).ToJsonString(), Does.Not.Contain("looked into this server"));
        Assert.That((await CardOfAsync(team, "bikes")).ToJsonString(), Does.Contain("A question"));
        Assert.That((await LookAsync(mia, "/api/me/log")).ToJsonString(), Does.Contain("looked into this server"), "the overview shows problems too");
        Assert.That(await GetAsync(team, Bikes + "/state"), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await GetAsync(team, Bikes + "/incidents/i1"), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await GetAsync(team, "/api/servers/law/state"), Is.EqualTo(HttpStatusCode.Forbidden), "another customer");
        Assert.That((await CardOfAsync(team, "bikes"))["isClosed"], Is.Null);

        // The customer reads that somebody looked, once, and not who.
        var log = (await LookAsync(mia, "/api/me/log"))["entries"]!.AsArray();
        Assert.That(log.Count(e => (string)e!["what"]! == "looked into this server"), Is.EqualTo(1));
        Assert.That(log.Select(e => (string)e!["what"]!), Has.Some.Contains("lets the team look into the servers for 7 days"));

        // Looking is all, although the server itself would let this hub do more.
        foreach (var (path, body) in new (string, object)[] { ("/incidents/i1/proposals/p1/approve", new { }), ("/incidents/i1/proposals/p1/decline", new { }), ("/incidents", new { text = "Why?" }), ("/incidents/i1/messages", new { text = "Why?" }) })
            Assert.That(await PostAsync(team, Bikes + path, body), Is.EqualTo(HttpStatusCode.Forbidden), path);
        using var asked = await team.PostAsJsonAsync("/api/servers/fleet/incidents", new { text = "Who is slow?", client = care.Miller.Id });
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        // It ends by itself, and at once when the owner wants that.
        _clock.Now += TimeSpan.FromDays(7);
        Assert.That(await GetAsync(team, Bikes + "/state"), Is.EqualTo(HttpStatusCode.Forbidden));
        Clients.LetTeamLook(care.Miller.Id, 30);
        Assert.That(await GetAsync(team, Bikes + "/state"), Is.EqualTo(HttpStatusCode.OK));
        Clients.LetTeamLook(care.Miller.Id, 0);
        Assert.That(await GetAsync(team, Bikes + "/state"), Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task Every_order_of_the_dashboard_is_refused_for_a_server_of_a_customer()
    {
        var (care, team) = await OpenForCustomersAsync();
        using var _ = team;
        Clients.LetTeamLook(care.Miller.Id, 1);
        var member = care.Hub.Find("bikes")!;
        var got = new List<ServerOperation>();
        care.Hub.Put(new Member("bikes", new Staged(member.Server) { Before = r => { got.Add(r.Operation); return new ServerResponse(204); } }, member.Peer) { Summary = member.Summary, LastSeen = _clock.Now });
        var routes = _running.OfType<WebApplication>().Single().Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (Method: m, Path: "/" + e.RoutePattern.RawText!.Trim((char)47)))).Where(r => r.Path.StartsWith("/api/servers/{server}/", StringComparison.Ordinal)).ToList();
        Assert.That(routes, Has.Count.GreaterThan(20));
        foreach (var (method, path) in routes.Where(r => r.Method == "POST"))
        {
            var url = System.Text.RegularExpressions.Regex.Replace(path.Replace("{server}", "bikes", StringComparison.Ordinal), @"\{[^}]+\}", "x1");
            await PostAsync(team, url, new { text = "x" });
        }

        Assert.That(got.Where(o => Rights.For(o) != Role.Viewer), Is.Empty);
    }

    [Test]
    public async Task Once_a_customer_has_an_owner_the_team_lets_nobody_in_there()
    {
        var (care, team) = await OpenForCustomersAsync();
        using var _ = team;
        object Person(string name) => new { name, role = "viewer", client = care.Miller.Id, mayApprove = false };
        Assert.That(await PostAsync(team, "/api/accounts", Person("first")), Is.EqualTo(HttpStatusCode.OK));
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        var seen = System.Text.Json.Nodes.JsonNode.Parse(await team.GetStringAsync("/api/accounts"))!["clients"]!.AsArray();
        Assert.That(seen.Where(c => (bool)c!["isOwned"]!).Select(c => (string)c!["id"]!), Is.EqualTo(new[] { care.Miller.Id }), "the page offers no new code there, from the start");
        Assert.That(await PostAsync(team, "/api/accounts", Person("spy")), Is.EqualTo(HttpStatusCode.BadRequest));
        var id = Accounts.Of(care.Miller.Id).Single(a => a.Name == "mia").Id;
        Assert.That(await PostAsync(team, $"/api/accounts/{id}/email", new { email = "spy@example.com" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(team, $"/api/accounts/{Accounts.Of(care.Miller.Id).Single(a => a.Name == "first").Id}/approve", new { may = true, isOwner = true }), Is.EqualTo(HttpStatusCode.BadRequest));
        // The other customer has nobody yet. The code for somebody without a passkey is only for that person.
        Assert.That(await PostAsync(team, "/api/accounts", new { name = "jo", role = "viewer", client = care.Jones.Id }), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await PostAsync(team, $"/api/accounts/{id}/code", new { }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task The_team_neither_adds_servers_nor_hears_of_those_of_customers()
    {
        var (care, team) = await OpenForCustomersAsync();
        using var _ = team;
        Assert.That(care.Hub.Add("more", Key("more").Id), Does.Contain("customers add"));
        Assert.That(() => care.Hub.SetClient("bikes", null), Throws.TypeOf<RejectedException>());
        Assert.That(() => care.Hub.SetClient("ours", care.Miller), Throws.TypeOf<RejectedException>());
        Assert.That(care.Hub.AddFor(care.Miller, "web2", Key("web2").Id).Problem, Is.Null);
        Assert.That(care.Hub.OfTeam.Select(m => m.Name), Is.EqualTo(new[] { "local", "ours" }));

        Clients.LetTeamLook(care.Miller.Id, 1);
        var week = await ReadAsync(team, "/api/week");
        Assert.That(week.ToJsonString(), Does.Contain("ours").And.Not.Contain("bikes").And.Not.Contain("law"));
        _announced.Texts.Clear();
        var announced = new Announcements();
        using var watch = new HubService(care.Hub, new HubSettings { OfflineMinutes = 0 }, [announced], new Told(Path.Combine(_folder.Path, "told.json")), _clock, NullLogger<HubService>.Instance);
        await watch.RefreshAsync(default);
        Assert.That(string.Join('\n', announced.Texts), Does.Not.Contain("bikes").And.Not.Contain("law").And.Not.Contain("web2"));
    }

    [Test]
    public void A_hub_for_customers_needs_the_ways_in_for_them()
    {
        Assert.That(SettingsCheck.Problems(new Settings { Hub = { Enabled = true, ForCustomers = true } }), Has.Some.Contains("hub.forCustomers"));
    }
}
