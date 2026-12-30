using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Tests;

/// <summary>People of a client whose server wants the signature of its owners.</summary>
public partial class FleetTests
{
    private const string OwnedFix = "/api/servers/bikes/signed/incidents/i1/proposals/p1/approve", Mode = "/api/servers/bikes/signed/actions/restart_service/mode";

    /// <summary>Replaces the server "bikes" with one that belongs to anna alone.</summary>
    private (FleetLink Link, FakeServices Services, Settings Settings, List<ServerRequest> Seen) StageOwned(Care care, TestPasskey owner, params Proposal[] waiting) => StageOwned(care, owner.Line, waiting);

    private (FleetLink Link, FakeServices Services, Settings Settings, List<ServerRequest> Seen) StageOwned(Care care, string owner, params Proposal[] waiting)
    {
        var (link, services, server, settings) = Owned(owner, waiting);
        List<ServerRequest> seen = [];
        var staged = new Staged(server) { Before = request => { seen.Add(request); return link.HandleAsync(request, default).GetAwaiter().GetResult(); } };
        care.Hub.Put(new Member("bikes", staged, care.Hub.Find("bikes")!.Peer) { Summary = server.Summary(), LastSeen = _clock.Now });
        return (link, services, settings, seen);
    }

    private async Task<Visitor> JoinAsOwnerAsync(Care care, string name, Client client)
    {
        var visitor = await JoinAsync(care, name, client);
        Assert.That(Accounts.SetMayApprove(Accounts.FindByName(name)!.Id, true, isOwner: true), Has.Property("IsOwner").True);
        return visitor;
    }

    private static async Task<(HttpStatusCode Status, string Text)> OrderAsync(Visitor who, string path, string text = "", ToSign? signed = null, TestPasskey? key = null)
    {
        using var response = await who.PostAsync(path, new { text, number = signed?.Number, signature = signed is null ? null : key!.Sign(signed) });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonNode> LookAsync(Visitor who, string path) => (await (await who.GetAsync(path)).Content.ReadFromJsonAsync<JsonNode>())!;

    private static async Task<ToSign> ToSignAsync(Visitor who, string path, string text = "")
    {
        using var response = await who.PostAsync(path, new { text });
        Assert.That((int)response.StatusCode, Is.EqualTo(ServerResponse.NeedsSignature), await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ToSign>())!;
    }

    [Test]
    public async Task The_owner_of_a_server_decides_over_a_hub_that_only_passes_it_on()
    {
        var care = await OpenForClientsAsync();
        using var anna = new TestPasskey("anna");
        using var eve = new TestPasskey("eve");
        var (link, services, settings, seen) = StageOwned(care, anna, Restart("p1"));
        using var __ = link;
        using var mia = await JoinAsOwnerAsync(care, "mia", care.Miller);

        var servers = await LookAsync(mia, "/api/servers");
        var card = servers["servers"]!.AsArray().Single(s => IsText(s!["name"], "bikes"))!;
        Assert.That(((bool)card["managed"]!, (bool)card["signs"]!), Is.EqualTo((false, true)));
        Assert.That(((bool)servers["me"]!["isOwner"]!, (string)servers["me"]!["approvalPage"]!), Is.EqualTo((true, "https://approve.quibbon.com")));

        // Without a signature, and with one that the server does not know.
        var asked = await ToSignAsync(mia, OwnedFix);
        Assert.That(asked.Text, Does.StartWith(NginxRestart));
        Assert.That((await OrderAsync(mia, OwnedFix, "", asked, eve)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(services.Restarted, Is.Empty);

        asked = await ToSignAsync(mia, OwnedFix);
        var (status, text) = await OrderAsync(mia, OwnedFix, "", asked, anna);
        Assert.That((status, services.Restarted.Count), Is.EqualTo((HttpStatusCode.OK, 1)), text);
        Assert.That(text, Does.Contain("\"succeeded\":true"));
        Assert.That((await OrderAsync(mia, OwnedFix, "", asked, anna)).Status, Is.Not.EqualTo(HttpStatusCode.OK), "twice");
        Assert.That(services.Restarted, Has.Count.EqualTo(1));

        // The signature is for one mode, and not for another.
        asked = await ToSignAsync(mia, Mode, "off");
        Assert.That((await OrderAsync(mia, Mode, "auto", asked, anna)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(seen.Where(r => r.Operation is ServerOperation.Approve or ServerOperation.ChooseMode).Select(r => (r.By, r.IsOfClient)), Is.All.EqualTo(("mia", true)));
        Assert.That(AuditText, Does.Contain("client_order").And.Contain("ChooseMode"));
        Assert.That(settings.Fleet.Owners, Has.Count.EqualTo(1));
    }

    /// <summary>Each role on every kind of route. The hub refuses before the server hears of it.</summary>
    [Test]
    public async Task Each_role_gets_as_far_as_it_should()
    {
        var care = await OpenForClientsAsync();
        using var anna = new TestPasskey("anna");
        var (link, services, _, seen) = StageOwned(care, anna, Restart("p1"));
        using var __ = link;
        using var max = await JoinAsync(care, "max", care.Miller);
        using var eva = await JoinAsync(care, "eva", care.Miller, may: true);
        using var mia = await JoinAsOwnerAsync(care, "mia", care.Miller);
        using var jo = await JoinAsOwnerAsync(care, "jo", care.Jones);
        using var stranger = new Visitor(care.Port);
        const string Base = "/api/servers/bikes/signed";
        const int No = 403, Sign = ServerResponse.NeedsSignature;
        foreach (var (path, text, look, approve, owner) in new[]
        {
            ("/incidents/i1/proposals/p1/approve", "", No, Sign, Sign),
            ("/incidents/i1/proposals/p1/decline", "", No, Sign, Sign),
            ("/actions/restart_service/mode", "off", No, No, Sign),
            ("/auto-block", "on", No, No, Sign),
            ("/alerts/load", "off", No, No, Sign),
            // Nobody can read a whole file before signing it.
            ("/memory/import", "{}", No, No, No),
        })
        {
            Assert.That((int)(await OrderAsync(stranger, Base + path, text)).Status, Is.EqualTo(401), path);
            seen.Clear();
            Assert.That((int)(await OrderAsync(max, Base + path, text)).Status, Is.EqualTo(look), path);
            Assert.That((int)(await OrderAsync(jo, Base + path, text)).Status, Is.EqualTo(No), $"{path} of another client");
            Assert.That(seen, Is.Empty, "the server heard of it");
            Assert.That((int)(await OrderAsync(eva, Base + path, text)).Status, Is.EqualTo(approve), path);
            Assert.That((int)(await OrderAsync(mia, Base + path, text)).Status, Is.EqualTo(owner), path);
        }

        // Asking the AI needs no signature, and also no less than the right to approve.
        Assert.That((await OrderAsync(max, $"{Base}/incidents", "Why?")).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await OrderAsync(eva, $"{Base}/incidents", "Why?")).Status, Is.EqualTo(HttpStatusCode.OK));

        // The way of before is only for servers that the team looks after.
        Assert.That((await ConfirmAsync(eva, OwnFix)).IsSuccessStatusCode, Is.False);
        // And the new one only for those that belong to the client.
        Stage(care);
        var refusal = await OrderAsync(mia, OwnedFix);
        Assert.That(refusal.Status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(refusal.Text, Does.Contain("The people who look after your servers"));
        StageOwned(care, anna, Restart("p1"));
        Clients.SetLimits(care.Miller.Id, null, null, Clients.Today.AddDays(-1));
        Assert.That((await OrderAsync(mia, OwnedFix)).Status, Is.EqualTo(HttpStatusCode.Forbidden), "after the last day");
        Assert.That(services.Restarted, Is.Empty);
    }

    /// <summary>What the page says next to a fix, for each role.</summary>
    [Test]
    public async Task Every_fix_of_an_own_server_can_be_approved_but_no_command_of_the_AI()
    {
        var care = await OpenForClientsAsync();
        using var anna = new TestPasskey("anna");
        // A kind of fix that people of a client may never approve where the team looks after the server.
        var (link, _, _, _) = StageOwned(care, anna, FixOf("p1", "block_address", ("address", "203.0.113.9")), FixOf("p2", "run_command", ("command", "true")));
        using var __ = link;
        using var max = await JoinAsync(care, "max", care.Miller);
        using var eva = await JoinAsync(care, "eva", care.Miller, may: true);
        async Task<List<(bool May, bool IsTold)>> FixesAsync(Visitor who) => [.. (await LookAsync(who, "/api/servers/bikes/incidents/i1"))["proposals"]!.AsArray().Select(p => (p!["effect"] is not null, p["whyNot"] is not null))];
        Assert.That(await FixesAsync(eva), Is.EqualTo(new[] { (true, false), (false, true) }));
        Assert.That(await FixesAsync(max), Is.EqualTo(new[] { (false, true), (false, true) }));
    }

    [Test]
    public async Task An_administrator_chooses_who_owns_and_a_file_cannot_make_an_owner_of_the_team()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsOwnerAsync(care, "mia", care.Miller);
        var id = Accounts.FindByName("mia")!.Id;
        Assert.That(Accounts.SetMayApprove(id, true)!.IsOwner, Is.False);
        Assert.That((bool)(await LookAsync(mia, "/api/servers"))["me"]!["isOwner"]!, Is.False, "at once");
        var none = Accounts.SetMayApprove(id, false, isOwner: true)!;
        Assert.That((none.MayApprove, none.IsOwner), Is.EqualTo((false, false)), "an owner always may approve");
    }
}
