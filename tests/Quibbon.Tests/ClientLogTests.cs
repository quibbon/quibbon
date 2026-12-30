using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Tests;

public partial class FleetTests
{
    private static async Task<List<string>> LogAsync(HttpClient http, string path) =>
        [.. (await ReadAsync(http, path))["entries"]!.AsArray().Select(e => $"{e!["by"]}|{e["what"]}|{e["server"]}").Reverse()];

    /// <summary>With a real connection, because the entries are made where it is.</summary>
    [Test]
    public async Task The_log_of_a_client_has_what_was_done_with_its_servers_while_they_were_its()
    {
        var (local, _, _) = Machine("local", "hub-secret", "manage");
        var hub = NewHub(local);
        var (web, _, webSettings) = Machine("web1", "bikes-shop", "manage", new Proposal("p1", "restart_service", Args.Of(("service", "bikes-shop")), "r", "Restart the service bikes-shop, or start it if it is stopped.", ""));
        await StartHubAsync(hub);
        await ConnectAsync(hub, "web1", web, webSettings);
        await UntilAsync(() => ((RemoteServer)hub.Find("web1")!.Server).IsConnected);
        var (miller, jones) = (Clients.Add(Miller), Clients.Add(Jones));
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        var url = await ServeAsync(hub, local, new FleetLead(hub, store, FleetLead.CreateDesk(hub, store, new ScriptedModel(), new LlmSettings(), [], _clock), "none"));
        using var anna = await SignInAsync(url, "anna", Role.Administrator);
        using var mia = await SignInAsync(url, "mia", miller);
        using var jo = await SignInAsync(url, "jo", jones);
        Task<HttpStatusCode> GiveAsync(string client) => PostAsync(anna, "/api/hub/servers/web1/client", new { client });
        Task<HttpStatusCode> SwitchAsync() => PostAsync(anna, $"/api/servers/web1/alerts/{AlertSwitches.AtOnce}", new { text = "off" });

        // Before it was theirs, while it was, with one order that the server refuses, and after.
        Assert.That(await SwitchAsync(), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await GiveAsync(miller.Id), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await PostAsync(anna, "/api/servers/web1/incidents/i1/proposals/p1/approve", new { }), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await PostAsync(anna, "/api/servers/web1/incidents/i1/proposals/nothing/approve", new { }), Is.AnyOf(HttpStatusCode.NotFound, HttpStatusCode.Conflict));
        Assert.That(await PostAsync(anna, "/api/servers/web1/notes", new { text = "the owner pays late" }), Is.AnyOf(HttpStatusCode.NoContent, HttpStatusCode.BadRequest));
        Assert.That(await GiveAsync(""), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await SwitchAsync(), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await GiveAsync(jones.Id), Is.EqualTo(HttpStatusCode.NoContent));
        // Any other way to the server counts too, such as the AI across all servers.
        var harness = new FleetHarness(hub, new HubPart(hub, _ => true));
        await UntilAsync(() => hub.Find("web1")!.Summary is not null || Refresh());
        var plan = await harness.PlanAsync("restart_service", Args.Of(("server", "web1"), ("service", "bikes-shop")), new ActionContext([]), default);
        await harness.ExecuteAsync("restart_service", Args.Of(("server", "web1"), ("service", "bikes-shop")), plan.Preview, new ActionContext([]), "ben", default);

        var ofMiller = await LogAsync(mia, "/api/me/log");
        Assert.That(ofMiller, Is.EqualTo(new[]
        {
            "mia|signed in|", "|added the server web1|web1",
            "|approved an action: Restart the service bikes-shop, or start it if it is stopped. It worked.|web1", "|took the server web1 away|web1",
        }));
        Assert.That((await LogAsync(anna, $"/api/clients/{miller.Id}/log"))[^2], Does.StartWith("anna|approved an action"));
        var ofJones = await LogAsync(jo, "/api/me/log");
        Assert.That(ofJones, Has.Count.EqualTo(3));
        Assert.That(ofJones[^1], Does.StartWith("|approved the action restart_service: Restart the service bikes-shop").And.EndWith("|web1"));
        foreach (var hidden in new[] { "anna", "ben", "pays late", "Jones" }) Assert.That(await mia.GetStringAsync("/api/me/log"), Does.Not.Contain(hidden));
        foreach (var hidden in new[] { "anna", "ben", "mia", "Miller" }) Assert.That(await jo.GetStringAsync("/api/me/log"), Does.Not.Contain(hidden));

        // Limits are for the team only, and nobody of a client gets the log of the team.
        await PostAsync(anna, $"/api/clients/{miller.Id}/limits", new { monthlyAi = 7_000_000 });
        Assert.That(await LogAsync(mia, "/api/me/log"), Is.EqualTo(ofMiller));
        Assert.That(await anna.GetStringAsync($"/api/clients/{miller.Id}/log"), Does.Contain("7,000,000"));
        Assert.That((await GetAsync(mia, $"/api/clients/{miller.Id}/log"), await GetAsync(anna, "/api/clients/0123/log"), await GetAsync(anna, "/api/me/log")), Is.EqualTo((HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.NotFound)));
        Clients.SetLimits(miller.Id, null, null, Clients.Today.AddDays(-1));
        Assert.That(await GetAsync(mia, "/api/me/log"), Is.EqualTo(HttpStatusCode.NotFound));

        bool Refresh()
        {
            hub.Find("web1")!.Summary = web.Summary();
            return true;
        }
    }

    [Test]
    public async Task The_log_of_a_client_has_its_people_and_shows_addresses_only_to_the_team()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones);
        using var owner = await SignInWithTokenAsync(care.Dashboard);
        Assert.That((await mia.SetAiKeyAsync(AnthropicReceiver.Key('m'))).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await mia.RemoveAiKeyAsync()).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        await PostAsync(owner, $"/api/accounts/{Accounts.FindByName("mia")!.Id}/email", new { email = "mia@example.com" });

        var seen = await (await mia.GetAsync("/api/me/log")).Content.ReadAsStringAsync();
        Assert.That(seen, Does.Contain("added the passkey").And.Contain("signed in with").And.Contain("set an AI key, which ends with mmmm").And.Contain("removed the AI key").And.Contain("wrote an e-mail address"));
        foreach (var hidden in new[] { "127.0.0.1", "\"jo\"", "Jones", "dashboard" }) Assert.That(seen, Does.Not.Contain(hidden));
        Assert.That(await owner.GetStringAsync($"/api/clients/{care.Miller.Id}/log"), Does.Contain("from 127.0.0.1").And.Contain("Somebody with the token of the dashboard"));
        Assert.That(await (await jo.GetAsync("/api/me/log")).Content.ReadAsStringAsync(), Does.Contain("signed in with").And.Not.Contain("mia").And.Not.Contain("AI key"));
    }
}

[TestFixture]
public sealed class ClientLogTests
{
    private readonly FakeClock _clock = new() { Now = new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.Zero) };
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private ClientLog New() => new(_folder.Path, new Hub(Path.Combine(_folder.Path, "servers.json"), null, _clock), _clock, NullLogger<ClientLog>.Instance);

    private static List<string> All(ClientLog log, bool forTeam)
    {
        var (found, before) = (new List<string>(), (long?)null);
        for (var i = 0; i < 1000; i++)
        {
            var page = log.Read("c1", before, forTeam);
            found.AddRange(page.Entries.Select(e => e.What));
            if (page.Older is null) return found;
            Assert.That(page.Older, Is.LessThan(before ?? long.MaxValue));
            before = page.Older;
        }

        throw new AssertionException("It never ends.");
    }

    [Test]
    public void Reading_page_by_page_finds_each_entry_once_whatever_its_length()
    {
        var log = New();
        var random = new Random(7);
        var expected = new List<string>();
        for (var i = 0; i < 2000; i++)
        {
            expected.Add($"{i} {new string('ä', random.Next(0, 290))}");
            log.Write("c1", "mia", expected[^1], isTeam: false, isForTeam: i % 3 == 0);
        }

        expected.Reverse();
        Assert.That(All(log, true), Is.EqualTo(expected));
        Assert.That(All(log, false), Is.EqualTo(expected.Where(e => int.Parse(e.Split(' ')[0], CultureInfo.InvariantCulture) % 3 != 0)));
        foreach (var odd in new long[] { -5, 0, 1, 77, long.MaxValue }) Assert.That(() => log.Read("c1", odd, true), Throws.Nothing);
        Assert.That(log.Read("c2", null, true).Entries, Is.Empty);
    }

    [Test]
    public void A_broken_line_costs_only_itself()
    {
        var log = New();
        log.Write("c1", "mia", "one", isTeam: false);
        File.AppendAllText(Path.Combine(_folder.Path, "c1.jsonl"), "{\"at\":\"2026");
        log.Write("c1", "mia", "two", isTeam: false);
        File.AppendAllText(Path.Combine(_folder.Path, "c1.jsonl"), new string('x', 200_000) + "\nnull\n{}\n");
        log.Write("c1", "mia", "three", isTeam: false);
        Assert.That(All(log, false), Is.EqualTo(new[] { "three", "two", "one" }));
    }

    [Test]
    public void Reading_stays_fast_when_the_file_is_large()
    {
        var line = JsonSerializer.Serialize(new ClientEntry(_clock.Now, "mia", "signed in with the passkey Laptop") { Detail = "from 192.0.2.7" }, JsonSerializerOptions.Web) + "\n";
        using (var file = File.CreateText(Path.Combine(_folder.Path, "c1.jsonl")))
            for (var i = 0; i < 400_000; i++) file.Write(line);
        var log = New();
        log.Read("c1", null, true);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) Assert.That(log.Read("c1", null, false).Entries, Has.Count.EqualTo(50));
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "20 times");
    }

    /// <summary>A new operation is either only looking, or an entry with words.</summary>
    [Test]
    public void Each_order_to_a_server_has_its_words()
    {
        foreach (var operation in Enum.GetValues<ServerOperation>())
            Assert.That(ClientLog.WordsFor(new ServerRequest(operation, "x") { Text = "on" }) is null, Is.EqualTo(ClientLog.OnlyLooks.Contains(operation)), $"{operation}");
        Assert.That(ClientLog.WordsFor(new ServerRequest(ServerOperation.AddNote, "i1") { Text = "secret" }), Does.Not.Contain("secret"));
    }
}
