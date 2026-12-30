using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Owners;
using Quibbon.Setup;

namespace Quibbon.Tests;

/// <summary>An owner decides who belongs to their organisation, and which servers. The servers believe only what an owner signed.</summary>
public partial class FleetTests
{
    private const string TeamPage = "https://approve.example.test";

    private string _approvals = "";
    private PeopleBook? _lists;
    private PeopleBook Lists => _lists ??= new PeopleBook(PeopleBook.FileIn(_folder.Path), Accounts, new Uri(TeamPage), _clock);
    private PeopleCare CareFor(Hub hub) => _care ??= new PeopleCare(hub, Lists, _clock, NullLogger<PeopleCare>.Instance);
    private PeopleCare? _care;

    /// <summary>The page for clients and the approval page are below one domain here, as they really are.</summary>
    private Task<Care> OpenForTeamsAsync()
    {
        _approvals = TeamPage;
        _accounts = new AccountBook(Path.Combine(_folder.Path, "accounts.json"), _clock) { HasNamesPerClient = true };
        return OpenForClientsAsync();
    }

    private async Task<Visitor> JoinTeamAsync(Care care, string name, Client client, string role = "owner")
    {
        var (account, code) = Accounts.Add(name, Role.Viewer, client.Id);
        Accounts.SetMayApprove(account.Id, role != "look", role == "owner");
        return await AcceptAsync(care, code);
    }

    private static async Task<Visitor> AcceptAsync(Care care, string code)
    {
        var visitor = new Visitor(care.Port) { SignedHost = "example.test" };
        Assert.That((await visitor.JoinAsync(code)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        return visitor;
    }

    private static TestPasskey OnApprovalPage(Visitor who, string name) => new(name, TeamPage, who.Own.Key, who.Own.Id);

    private static async Task<(HttpStatusCode Status, JsonNode? Answer)> ChangeAsync(Visitor who, string what, string about = "", string name = "", string role = "", Visitor? signer = null, string? sentRole = null)
    {
        var change = new JsonObject { ["what"] = what, ["about"] = about, ["name"] = name, ["role"] = role, ["email"] = "", ["mail"] = false };
        using var asked = await who.PostAsync("/api/team/ask", change);
        if (!asked.IsSuccessStatusCode) return (asked.StatusCode, null);
        var signed = JsonSerializer.SerializeToNode(await who.SignAsync(asked, signer?.Own))!;
        foreach (var part in new[] { "ticket", "credential" }) change[part] = signed[part]?.DeepClone();
        if (sentRole is not null) change["role"] = sentRole;
        using var response = await who.PostAsync("/api/team", change);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? JsonNode.Parse(text) : null);
    }

    private static async Task<JsonNode> TeamAsync(Visitor who) => await LookAsync(who, "/api/team");

    private static PeopleList ListIn(JsonNode asked) => new((string)asked["team"]!, (int)asked["version"]!, (string)asked["text"]!);

    private static async Task<HttpStatusCode> SignListAsync(Visitor who, PeopleList list, TestPasskey key)
    {
        var signature = key.Sign(list);
        using var response = await who.PostAsync("/api/team/list", new { version = list.Version, number = signature.Number, signature = signature.Answer });
        return response.StatusCode;
    }

    /// <summary>A server of the client that trusts only this passkey, as after the command.</summary>
    private (FleetLink Link, OwnerDesk Desk, FakeServices Services) StageJoined(Care care, string label, Client client, string owner, int firstList = 0, params Proposal[] waiting)
    {
        var (server, services, settings) = Machine(label, "nginx", "owner", waiting);
        (settings.Fleet.Owners, settings.Fleet.ApprovalPage, settings.Fleet.FirstList) = ([owner], TeamPage, firstList);
        var desk = DeskFor(settings, label);
        var link = new FleetLink(settings.Fleet, Key(label), server, NullLogger<FleetLink>.Instance, owners: desk);
        var member = care.Hub.FindOf(client.Id, label)!;
        care.Hub.Put(new Member(member.Name, new Staged(server) { Before = request => link.HandleAsync(request, default).GetAwaiter().GetResult() }, member.Peer) { Summary = server.Summary(), LastSeen = _clock.Now });
        return (link, desk, services);
    }

    private OwnerDesk DeskFor(Settings settings, string name) => new(settings, new AuditLog(Path.Combine(_folder.Path, name, "audit.jsonl"), _clock), _clock, Path.Combine(_folder.Path, name, "people.json"));

    private static string Reason(OwnerDesk desk, PeopleList list, params PeopleSignature[] signatures) =>
        Assert.ThrowsAsync<RejectedException>(() => desk.ChangePeopleAsync(new SignedPeople(list, signatures), default))!.Message;

    private static async Task<string> NamesAsync(OwnerDesk desk) => string.Join(' ', (await desk.PeopleAsync(default)).Keys.Select(k => k.Name));

    [Test]
    public async Task A_server_takes_a_list_of_people_only_from_an_owner_whom_it_knows()
    {
        using var anna = new TestPasskey("anna");
        using var ben = new TestPasskey("ben");
        using var max = new TestPasskey("max");
        using var eve = new TestPasskey("eve");
        Directory.CreateDirectory(Path.Combine(_folder.Path, "web1"));
        var settings = new Settings { Fleet = { Hub = Key("hub").Id, Access = "owner", Owners = [anna.Line], ApprovalPage = TestPasskey.Page } };
        var desk = DeskFor(settings, "web1");
        static PeopleList List(int version, params OwnerKey[] keys) => new("t1", version, PeopleList.Write(keys));

        var first = List(1, anna.Key(), ben.Key(), max.Key(onlyApproves: true));
        Assert.That(Reason(desk, first, eve.Sign(first)), Does.Contain("No owner that this server knows"));
        Assert.That(Reason(desk, first), Is.Not.Empty, "without a signature");
        // Whoever is on the new list and not on the old one cannot put themselves there.
        Assert.That(Reason(desk, first, ben.Sign(first)), Does.Contain("No owner that this server knows"));
        var signed = anna.Sign(first);
        Assert.That(Reason(desk, List(1, anna.Key(), eve.Key()), signed), Is.Not.Empty, "another text");
        Assert.That(Reason(desk, first with { Version = 2 }, signed), Is.Not.Empty, "another number");
        Assert.That(Reason(desk, first with { Team = "t2" }, signed), Is.Not.Empty, "another client");
        Assert.That(Reason(desk, first, signed with { Number = "other" }), Is.Not.Empty);
        Assert.That(await NamesAsync(desk), Is.EqualTo("anna"));

        Assert.That(await desk.ChangePeopleAsync(new SignedPeople(first, [eve.Sign(first), signed]), default), Is.EqualTo(1), "one good signature is enough");
        Assert.That(await NamesAsync(desk), Is.EqualTo("anna ben max"));
        Assert.That(Reason(desk, first, signed), Does.Contain("newer list"), "twice");

        // Somebody who may only approve cannot make themselves an owner.
        var more = List(2, anna.Key(), ben.Key(), max.Key());
        Assert.That(Reason(desk, more, max.Sign(more)), Does.Contain("No owner that this server knows"));
        // Ben removes anna. Her old list does not bring her back, and neither does a restart.
        var without = List(5, ben.Key());
        Assert.That(await desk.ChangePeopleAsync(new SignedPeople(without, [ben.Sign(without)]), default), Is.EqualTo(5));
        var back = List(3, anna.Key(), ben.Key());
        Assert.That(Reason(desk, back, ben.Sign(back)), Does.Contain("newer list"));
        var again = List(6, anna.Key());
        Assert.That(Reason(desk, again, anna.Sign(again)), Does.Contain("No owner that this server knows"));
        desk = DeskFor(settings, "web1");
        Assert.That((await desk.PeopleAsync(default)).Version, Is.EqualTo(5));
        Assert.That(await NamesAsync(desk), Is.EqualTo("ben"));
        var others = List(9, ben.Key()) with { Team = "t2" };
        Assert.That(Reason(desk, others, ben.Sign(others)), Does.Contain("somebody else"));

        // Root runs the command again: the way back for whoever lost every passkey. A hub from an old backup cannot offer an older list then.
        (settings.Fleet.Owners, settings.Fleet.FirstList) = ([eve.Line], 7);
        desk = DeskFor(settings, "web1");
        Assert.That(await NamesAsync(desk), Is.EqualTo("eve"));
        var old = List(6, eve.Key());
        Assert.That(Reason(desk, old, eve.Sign(old)), Does.Contain("newer list"));
        var next = List(7, eve.Key());
        Assert.That(await desk.ChangePeopleAsync(new SignedPeople(next, [eve.Sign(next)]), default), Is.EqualTo(7));

        // Without fleet.access "owner", nobody can make themselves one.
        settings.Fleet.Access = "view";
        desk = DeskFor(settings, "web1");
        next = List(8, eve.Key());
        Assert.That(Reason(desk, next, eve.Sign(next)), Does.Contain("no owners"));
    }

    [Test]
    public void A_list_of_people_is_exact()
    {
        using var anna = new TestPasskey("anna");
        using var ben = new TestPasskey("ben");
        var good = PeopleList.Write([ben.Key(onlyApproves: true), anna.Key()]);
        Assert.That(good, Does.Match(@"\Aowner anna \S+\napprover ben \S+\z"));
        Assert.That(new PeopleList("t1", 1, good).Read()!.Select(k => (k.Name, k.OnlyApproves)), Is.EqualTo(new[] { ("anna", false), ("ben", true) }));
        var (a, b) = (good.Split('\n')[0], good.Split('\n')[1]);
        foreach (var text in new[] { "", b, a + "\n", "\n" + a, a + "\r\n" + b, a + "\n" + a, a + "\n" + a.Replace("owner", "approver", StringComparison.Ordinal), a.Replace("owner ", "owner  ", StringComparison.Ordinal), "Owner" + a[5..], a + " x", a.Replace("anna", "an na", StringComparison.Ordinal) })
            Assert.That(new PeopleList("t1", 1, text).Read(), Is.Null, text);
        Assert.That(new[] { new PeopleList("t1", 0, good), new PeopleList("", 1, good), new PeopleList("t 1", 1, good) }.Select(l => l.Read()), Is.All.Null);
    }

    [Test]
    public async Task An_owner_invites_somebody_and_the_servers_know_them_after_a_signature()
    {
        var care = await OpenForTeamsAsync();
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        using var key = OnApprovalPage(mia, "mia");
        var (link, desk, services) = StageJoined(care, "bikes", care.Miller, key.Line, 0, Restart("p1"), Restart("p2"));
        using var __ = link;
        Assert.That((bool)(await LookAsync(mia, "/api/servers"))["me"]!["mustSign"]!, Is.True, "a server waits for the first list");

        // The same passkey signs in, and approves on the server.
        Assert.That((await mia.SignInAsync()).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var (status, made) = await ChangeAsync(mia, "add", name: "max", role: "approve");
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        using var max = await AcceptAsync(care, ((string)made!["link"]!).Split("#join/")[1]);
        using var maxKey = OnApprovalPage(max, "max");
        var team = await TeamAsync(mia);
        Assert.That(team["people"]!.AsArray().Select(p => ((string)p!["name"]!, (string)p["role"]!, (bool)p["waits"]!)), Is.EquivalentTo(new[] { ("mia", "owner", true), ("max", "approve", true) }));

        // On the hub, max may approve. The server does not know that yet.
        var asked = await ToSignAsync(max, OwnedFix);
        Assert.That((await OrderAsync(max, OwnedFix, "", asked, maxKey)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        var list = ListIn(team["toSign"]!);
        Assert.That(await SignListAsync(mia, list, maxKey), Is.EqualTo(HttpStatusCode.Conflict).Or.EqualTo(HttpStatusCode.BadRequest), "with the passkey of somebody else");
        Assert.That(await SignListAsync(max, list, maxKey), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await SignListAsync(mia, list, key), Is.EqualTo(HttpStatusCode.NoContent));
        await CareFor(care.Hub).PassOnAsync(default);
        Assert.That(await NamesAsync(desk), Is.EqualTo("mia max"));
        Assert.That((bool)(await LookAsync(mia, "/api/servers"))["me"]!["mustSign"]!, Is.False);
        Assert.That((await TeamAsync(mia))["toSign"], Is.Null);
        asked = await ToSignAsync(max, OwnedFix);
        Assert.That((await OrderAsync(max, OwnedFix, "", asked, maxKey)).Status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(services.Restarted, Has.Count.EqualTo(1));

        // Removed: at once on the hub, and with the next signature on the server.
        var id = (string)team["people"]!.AsArray().Single(p => IsText(p!["name"], "max"))!["id"]!;
        Assert.That((await ChangeAsync(mia, "remove", id)).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await max.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        list = ListIn((await TeamAsync(mia))["toSign"]!);
        Assert.That(list.Version, Is.EqualTo(2));
        // The hub is started again from an old file meanwhile, which must not undo a number that a server has.
        Assert.That(await SignListAsync(mia, list, key), Is.EqualTo(HttpStatusCode.NoContent));
        await CareFor(care.Hub).PassOnAsync(default);
        Assert.That(await NamesAsync(desk), Is.EqualTo("mia"));
        Assert.That(AuditText, Does.Contain("client_people_signed").And.Contain("account_removed"));
        Assert.That(new PeopleBook(PeopleBook.FileIn(_folder.Path), Accounts, new Uri(TeamPage), _clock).Latest(care.Miller.Id)!.List, Is.EqualTo(list), "after a restart");
        Assert.That(Lists.Latest(care.Jones.Id), Is.Null);
    }

    [Test]
    public async Task A_server_that_was_away_gets_every_list_that_it_needs()
    {
        var care = await OpenForTeamsAsync();
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        using var key = OnApprovalPage(mia, "mia");
        var (link, desk, _) = StageJoined(care, "bikes", care.Miller, key.Line);
        using var __ = link;
        Assert.That(await SignListAsync(mia, Lists.ToSign(care.Miller.Id)!, key), Is.EqualTo(HttpStatusCode.NoContent));
        // Mia makes zoe an owner, and zoe removes mia. The server is off all the time, and knows only mia.
        using var zoe = await JoinTeamAsync(care, "zoe", care.Miller);
        using var zoeKey = OnApprovalPage(zoe, "zoe");
        Assert.That(await SignListAsync(mia, Lists.ToSign(care.Miller.Id)!, key), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await ChangeAsync(zoe, "remove", Accounts.Of(care.Miller.Id).Single(a => a.Name == "mia").Id)).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await SignListAsync(zoe, Lists.ToSign(care.Miller.Id)!, zoeKey), Is.EqualTo(HttpStatusCode.NoContent));
        await CareFor(care.Hub).PassOnAsync(default);
        Assert.That(((await desk.PeopleAsync(default)).Version, await NamesAsync(desk)), Is.EqualTo((3, "zoe")));

        // One that knows nobody of them says so on the page. Only the command helps there.
        using var lost = new TestPasskey("lost", TeamPage);
        Assert.That(care.Hub.AddFor(care.Miller, "web2", Key("web2").Id).Problem, Is.Null);
        var (other, otherDesk, _) = StageJoined(care, "web2", care.Miller, lost.Line);
        using var ___ = other;
        await CareFor(care.Hub).PassOnAsync(default);
        Assert.That((await TeamAsync(zoe))["servers"]!.AsArray().Select(s => ((string)s!["name"]!, (bool)s["isBehind"]!)), Is.EquivalentTo(new[] { ("bikes", false), ("web2", true) }));
        Assert.That(await NamesAsync(otherDesk), Is.EqualTo("lost"));
    }

    [Test]
    public async Task Only_an_owner_changes_the_people_and_only_their_own()
    {
        var care = await OpenForTeamsAsync();
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        using var eva = await JoinTeamAsync(care, "eva", care.Miller, "approve");
        using var max = await JoinTeamAsync(care, "max", care.Miller, "look");
        using var jo = await JoinTeamAsync(care, "jo", care.Jones);
        string IdOf(Client client, string name) => Accounts.Of(client.Id).Single(a => a.Name == name).Id;
        foreach (var who in new[] { eva, max })
        {
            Assert.That((await ChangeAsync(who, "add", name: "zoe", role: "owner")).Status, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((await who.PostAsync("/api/team", new { what = "add", name = "zoe", role = "owner" })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((await who.PostAsync("/api/team/servers", new { name = "web2" })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((await who.GetAsync("/api/team")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }

        // The passkey signs one change, by one person.
        Assert.That((await ChangeAsync(mia, "role", IdOf(care.Miller, "max"), role: "approve", sentRole: "owner")).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await ChangeAsync(mia, "role", IdOf(care.Miller, "max"), role: "approve", signer: eva)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        foreach (var what in new[] { "role", "code", "remove" }) Assert.That((await ChangeAsync(mia, what, IdOf(care.Jones, "jo"), role: "look")).Status, Is.EqualTo(HttpStatusCode.NotFound), what);
        foreach (var what in new[] { "role", "code", "remove" }) Assert.That((await ChangeAsync(mia, what, IdOf(care.Miller, "mia"), role: "look")).Status, Is.EqualTo(HttpStatusCode.Conflict), $"{what} for oneself, so an owner stays");
        Assert.That((await ChangeAsync(mia, "server", "law")).Status, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await ChangeAsync(mia, "add", name: "zoe", role: "administrator")).Status, Is.EqualTo(HttpStatusCode.BadRequest).Or.EqualTo(HttpStatusCode.Conflict));
        Assert.That(Accounts.All.Select(a => (a.Name, a.MayApprove, a.IsOwner, a.Passkeys.Count)), Is.EquivalentTo(new[] { ("mia", true, true, 1), ("eva", true, false, 1), ("max", false, false, 1), ("jo", true, true, 1) }));

        // The same name may be there at another client, and neither hears of the other.
        Assert.That((await ChangeAsync(mia, "add", name: "jo", role: "look")).Status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await ChangeAsync(mia, "add", name: "jo", role: "look")).Status, Is.Not.EqualTo(HttpStatusCode.OK));
        Assert.That((await jo.SignInAsync()).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await TeamAsync(jo))["people"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That((await ChangeAsync(mia, "role", IdOf(care.Miller, "eva"), role: "look")).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Clients.SetLimits(care.Miller.Id, null, null, Clients.Today.AddDays(-1));
        Assert.That((await ChangeAsync(mia, "remove", IdOf(care.Miller, "max"))).Status, Is.EqualTo(HttpStatusCode.Forbidden), "after the last day");
    }

    [Test]
    public async Task A_command_adds_one_server_to_the_client_whose_owner_made_it()
    {
        var care = await OpenForTeamsAsync();
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        using var jo = await JoinTeamAsync(care, "jo", care.Jones);
        using var server = new Visitor(care.Port);
        async Task<string> CodeAsync(Visitor who, string name, bool again = false)
        {
            using var response = await who.PostAsync("/api/team/servers", new { name, again });
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
            var made = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
            Assert.That(ListIn(made["list"]!).Read(), Is.Not.Null);
            return (string)made["code"]!;
        }

        async Task<(HttpStatusCode, string)> UseAsync(string code, string id)
        {
            using var response = await server.PostAsync("/api/client/server", new { code, id, owners = new[] { care.Miller, care.Jones }.SelectMany(c => Accounts.Of(c.Id)).SelectMany(PeopleBook.LinesOf).Select(k => k.Id) });
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var code = await CodeAsync(mia, "web1");
        Assert.That((await UseAsync(new string('0', 32), Key("a").Id)).Item1, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await UseAsync(code, "nonsense")).Item1, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(await UseAsync(code, Key("a").Id), Is.EqualTo((HttpStatusCode.OK, "{\"name\":\"web1\"}")));
        Assert.That(await UseAsync(code, Key("a").Id), Is.EqualTo((HttpStatusCode.OK, "{\"name\":\"web1\"}")), "the answer got lost, and the command runs again");
        Assert.That((await UseAsync(code, Key("b").Id)).Item1, Is.EqualTo(HttpStatusCode.NotFound), "another server");
        Assert.That((await mia.PostAsync("/api/team/servers", new { name = "web1" })).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

        // The other client has the same name for its own, and nobody but the team sees a difference.
        Assert.That(await UseAsync(await CodeAsync(jo, "web1"), Key("b").Id), Is.EqualTo((HttpStatusCode.OK, "{\"name\":\"web1\"}")));
        Assert.That((care.Hub.FindOf(care.Miller.Id, "web1")!.Name, care.Hub.FindOf(care.Jones.Id, "web1")!.Name), Is.EqualTo(("web1", "web1.2")));
        Assert.That((await LookAsync(jo, "/api/servers"))["servers"]!.AsArray().Select(s => (string)s!["name"]!), Is.EquivalentTo(new[] { "law", "web1" }));
        Assert.That((await (await jo.GetAsync("/api/servers")).Content.ReadAsStringAsync()), Does.Not.Contain("web1.2"));
        // A server that is there already cannot be taken over.
        var (status, why) = await UseAsync(await CodeAsync(jo, "web9"), Key("a").Id);
        Assert.That(status, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(why, Does.Not.Contain("web1").And.Not.Contain(Miller));

        // Once more for the same server, and for no other.
        Assert.That((await mia.PostAsync("/api/team/servers", new { name = "web7", again = true })).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        code = await CodeAsync(mia, "web1", again: true);
        Assert.That((await UseAsync(code, Key("c").Id)).Item1, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await UseAsync(code, Key("a").Id)).Item1, Is.EqualTo(HttpStatusCode.OK));

        code = await CodeAsync(mia, "web3");
        _clock.Now += TimeSpan.FromMinutes(61);
        Assert.That((await UseAsync(code, Key("c").Id)).Item1, Is.EqualTo(HttpStatusCode.NotFound), "after an hour");
        _clock.Now -= TimeSpan.FromMinutes(61);
        Assert.That((await ChangeAsync(mia, "server", "web1")).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((care.Hub.FindOf(care.Miller.Id, "web1"), care.Hub.FindOf(care.Jones.Id, "web1")?.Name), Is.EqualTo(((Member?)null, "web1.2")));
        Clients.SetLimits(care.Miller.Id, 1, null, null);
        Assert.That((await mia.PostAsync("/api/team/servers", new { name = "web4" })).StatusCode, Is.EqualTo(HttpStatusCode.Conflict), "as many as it may have");
        Assert.That(AuditText, Does.Contain("client_server_added").And.Contain("client_server_removed"));
    }

    [Test]
    public async Task The_command_of_the_approval_page_on_a_server()
    {
        using var anna = new TestPasskey("anna");
        var path = Path.Combine(_folder.Path, "quibbon.json");
        await File.WriteAllTextAsync(path, "{\n  // Mine\n  \"harness\": { \"dryRun\": true }\n}\n");
        var hub = $"hub.example.com:5089/{Key("hub").Id}";
        Assert.That(new[] { "0", "-1", "x", "" }.Select(l => TrustCommand.Join(path, hub, manage: false, [anna.Line], [], l)), Is.All.EqualTo(2));
        Assert.That((TrustCommand.Join(path, hub, manage: true, act: true), TrustCommand.Join(path, hub, manage: false, firstList: "3")), Is.EqualTo((2, 2)));
        Assert.That(TrustCommand.HasHub(path), Is.False);
        Assert.That(TrustCommand.Join(path, hub, manage: false, [anna.Line], [], "3"), Is.Zero);
        Assert.That(await File.ReadAllTextAsync(path), Does.Contain("\"dryRun\": true"));
        Assert.That(TrustCommand.Join(path, hub, manage: false, [anna.Line], [], "3", act: true), Is.Zero);
        Assert.That(await File.ReadAllTextAsync(path), Does.Contain("// Mine").And.Contain("\"dryRun\": false"));
        var fleet = JsonDocument.Parse(await File.ReadAllTextAsync(TrustCommand.FileFor(path))).RootElement.GetProperty("fleet");
        Assert.That((fleet.GetProperty("firstList").GetInt32(), fleet.GetProperty("access").GetString()), Is.EqualTo((3, "owner")));

        var code = new string('a', 32);
        var (status, body) = (HttpStatusCode.OK, "{\"name\":\"web1\"}");
        List<string> sent = [];
        using var http = new HttpClient(new Answers(async request =>
        {
            sent.Add($"{request.Method} {request.RequestUri} {string.Join(',', request.Headers.GetValues("Origin"))} {await request.Content!.ReadAsStringAsync()}");
            return new HttpResponseMessage(status) { Content = new StringContent(body, null, "application/json") };
        }));
        async Task<(int Code, string Said)> RunAsync(string link)
        {
            using var said = new StringWriter();
            return (await LinkCommand.RunAsync(link, "id1", ["key1"], http, said, said, default), said.ToString());
        }

        foreach (var bad in new[] { "", $"http://app.example.com/#server/{code}", $"https://app.example.com/#join/{code}", $"https://app.example.com/#server/{code}x" }) Assert.That((await RunAsync(bad)).Code, Is.EqualTo(2), bad);
        Assert.That(sent, Is.Empty);
        var (exit, text) = await RunAsync($"https://app.example.com/#server/{code}");
        Assert.That((exit, sent.Single()), Is.EqualTo((0, $$"""POST https://app.example.com/api/client/server https://app.example.com {"code":"{{code}}","id":"id1","owners":["key1"]}""")));
        Assert.That(text, Does.Contain("added as web1"));
        (status, body) = (HttpStatusCode.NotFound, "{\"message\":\"Not good any more.\\u001b[2J\"}");
        (exit, text) = await RunAsync($"https://app.example.com/#server/{code}");
        Assert.That(exit, Is.EqualTo(2));
        Assert.That(text, Does.Contain("Not good any more.").And.None.EqualTo('\u001b'));
        (status, body) = (HttpStatusCode.OK, "<html>");
        Assert.That((await RunAsync($"https://app.example.com/#server/{code}")).Code, Is.EqualTo(2));
    }

    private sealed class Answers(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request);
    }
}
