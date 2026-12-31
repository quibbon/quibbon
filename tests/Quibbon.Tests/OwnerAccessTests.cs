using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Owners;
using Quibbon.Setup;

namespace Quibbon.Tests;

/// <summary>A server whose hub may only pass on what an owner signed.</summary>
public partial class FleetTests
{
    private const string NginxRestart = "Restart the service nginx, or start it if it is stopped.";

    private static Proposal Restart(string id) => new(id, "restart_service", Args.Of(("service", "nginx")), "r", NginxRestart, "");

    private (FleetLink Link, FakeServices Services, LocalServer Server, Settings Settings) Owned(TestPasskey owner, params Proposal[] waiting) => Owned(owner.Line, waiting);

    private (FleetLink Link, FakeServices Services, LocalServer Server, Settings Settings) Owned(string owner, params Proposal[] waiting)
    {
        var (server, services, settings) = Machine("web1", "nginx", "owner", waiting);
        (settings.Fleet.Owners, settings.Fleet.ApprovalPage) = ([owner], TestPasskey.Page);
        var desk = new OwnerDesk(settings, new AuditLog(Path.Combine(_folder.Path, "web1", "audit.jsonl"), _clock), _clock, Path.Combine(_folder.Path, "web1", "people.json"));
        return (new FleetLink(settings.Fleet, Key("web1"), server, NullLogger<FleetLink>.Instance, owners: desk), services, server, settings);
    }

    private static async Task<ToSign> AskAsync(FleetLink link, ServerRequest request)
    {
        var response = await link.HandleAsync(request, default);
        Assert.That(response.Status, Is.EqualTo(ServerResponse.NeedsSignature), $"{request.Operation}: {response.Message}");
        return response.Read<ToSign>();
    }

    [Test]
    public async Task An_owner_approves_over_a_hub_that_cannot()
    {
        using var anna = new TestPasskey("anna");
        var (link, services, _, _) = Owned(anna, Restart("p1"));
        using var __ = link;
        var approve = new ServerRequest(ServerOperation.Approve, "i1") { Proposal = "p1", By = "the boss" };

        var asked = await AskAsync(link, approve);
        Assert.That(services.Restarted, Is.Empty, "without a signature");
        Assert.That((asked.Server, asked.Machine, asked.Choice, asked.Text), Is.EqualTo((Key("web1").Id, Environment.MachineName, "approve", $"{NginxRestart}\n\nAction: restart_service\nservice: nginx")));

        var signed = approve with { Number = asked.Number, Signature = anna.Sign(asked) };
        Assert.That((await link.HandleAsync(signed, default)).Status, Is.EqualTo(200));
        Assert.That(services.Restarted, Is.EqualTo(new[] { "nginx" }));
        var audit = File.ReadAllText(Path.Combine(_folder.Path, "web1", "audit.jsonl"));
        Assert.That(audit, Does.Contain("owner_signed").And.Contain("anna, with a passkey").And.Not.Contain("the boss"));
    }

    [Test]
    public async Task A_signature_is_only_for_what_was_shown()
    {
        using var anna = new TestPasskey("anna");
        using var eve = new TestPasskey("eve");
        var (link, services, _, _) = Owned(anna, Restart("p1"), Restart("p2"));
        using var __ = link;
        var approve = new ServerRequest(ServerOperation.Approve, "i1") { Proposal = "p1" };
        var decline = approve with { Operation = ServerOperation.Decline };
        async Task<string> Try(ServerRequest request, ToSign asked, OwnerSignature signature)
        {
            var response = await link.HandleAsync(request with { Number = asked.Number, Signature = signature }, default);
            Assert.That(response.Status, Is.EqualTo(403));
            return response.Message;
        }

        var asked = await AskAsync(link, approve);
        // The other proposal has the same text.
        Assert.That(await Try(approve with { Proposal = "p2" }, asked, anna.Sign(asked)), Does.Contain("Something else"));
        Assert.That(await Try(decline, asked, anna.Sign(asked)), Does.Contain("Something else"));
        Assert.That(await Try(approve, asked, anna.Sign(asked with { Text = "Renew the certificate." })), Does.Contain("Something else"));
        Assert.That(await Try(approve, asked, anna.Sign(asked with { Machine = "test" })), Does.Contain("Something else"));
        Assert.That(await Try(approve, asked, anna.Sign(asked, "https://app.example.com")), Does.Contain("another page"));
        Assert.That(await Try(approve, asked, eve.Sign(asked)), Does.Contain("does not know the passkey"));
        Assert.That(await Try(approve, asked with { Number = "x" }, anna.Sign(asked with { Number = "x" })), Does.Contain("did not ask"));
        _clock.Now += TimeSpan.FromMinutes(3);
        Assert.That(await Try(approve, asked, anna.Sign(asked)), Does.Contain("too long"));
        Assert.That(services.Restarted, Is.Empty);

        var declined = await AskAsync(link, decline);
        Assert.That((await link.HandleAsync(decline with { Number = declined.Number, Signature = anna.Sign(declined) }, default)).Status, Is.EqualTo(204));
        // It is over, so there is nothing to sign any more.
        Assert.That((await link.HandleAsync(decline with { Number = declined.Number, Signature = anna.Sign(declined) }, default)).Status, Is.EqualTo(404));
        Assert.That(services.Restarted, Is.Empty);
    }

    [Test]
    public async Task What_is_run_directly_is_signed_with_all_its_arguments_and_once()
    {
        using var anna = new TestPasskey("anna");
        var (link, services, _, _) = Owned(anna);
        using var __ = link;
        var plan = new ServerRequest(ServerOperation.Plan, "restart_service") { Arguments = Args.Of(("service", "nginx")) };
        var preview = JsonDocument.Parse((await link.HandleAsync(plan, default)).Json).RootElement.GetProperty("preview").GetString()!;
        var run = plan with { Operation = ServerOperation.Execute, Text = preview };
        Assert.That((await link.HandleAsync(run with { Text = "Something nice." }, default)).Status, Is.EqualTo(400));

        var asked = await AskAsync(link, run);
        var signed = run with { Number = asked.Number, Signature = anna.Sign(asked) };
        Assert.That((await link.HandleAsync(signed with { Evidence = ["more"] }, default)).Status, Is.EqualTo(403));
        Assert.That((await link.HandleAsync(signed, default)).Status, Is.EqualTo(200));
        Assert.That((await link.HandleAsync(signed, default)).Message, Does.Contain("used already"));
        Assert.That(services.Restarted, Has.Count.EqualTo(1));
    }

    /// <summary>A hub that somebody took over sends everything there is, with whatever might fit, and gets no further than looking and asking.</summary>
    [Test]
    public async Task Nothing_that_needs_an_owner_happens_without_one()
    {
        using var anna = new TestPasskey("anna");
        var (link, services, server, _) = Owned(anna, Restart("p1"));
        using var __ = link;
        async Task<string> StateAsync() => (await server.CallAsync(new ServerRequest(ServerOperation.State), default)).Json;
        var before = await StateAsync();
        const string Automation = """{"name":"Look","task":"Look at x.","everyMinutes":60,"mayAct":true}""";
        string[] texts = ["", "on", "off", "auto", "ask", "x", "[\"i1\"]", "{}", Automation, """{"services":["docker:x"]}""", """{"id":"","name":"x","everyMinutes":60,"lateMinutes":5}""", NginxRestart];
        var forged = new OwnerSignature("YW5uYQ", "e30", "e30", "e30");
        List<string> done = [];
        foreach (var operation in Enum.GetValues<ServerOperation>().Where(o => OwnerRequests.Of(new ServerRequest(o)) is Need.Owner or Need.Refused))
            foreach (var name in new[] { "", "i1", "load", "restart_service", "run_command", "Look", "8.8.8.8", "trial", "replace" })
                foreach (var text in texts)
                    foreach (var signature in new[] { null, forged })
                    {
                        var request = new ServerRequest(operation, name) { Text = text, Proposal = "p1", Arguments = Args.Of(("service", "nginx")), Signature = signature, Number = signature is null ? "" : "x" };
                        if (OwnerRequests.Of(request) == Need.Nothing) continue;
                        if ((await link.HandleAsync(request, default)).IsOk) done.Add($"{operation} {name} {text}");
                    }

        Assert.That(done, Is.Empty);
        Assert.That(services.Restarted, Is.Empty);
        Assert.That(await StateAsync(), Is.EqualTo(before));
        Assert.That(File.Exists(Path.Combine(_folder.Path, "web1", "audit.jsonl")), Is.False, "nothing was signed or run");
        Assert.That((await server.CallAsync(new ServerRequest(ServerOperation.Incident, "i1"), default)).Read<Incident>().Proposals.Single().State, Is.EqualTo(ProposalState.Pending));
    }

    [Test]
    public async Task Somebody_who_may_approve_cannot_sign_for_more()
    {
        using var anna = new TestPasskey("anna");
        using var ben = new TestPasskey("ben");
        var (first, services, server, settings) = Owned(anna, Restart("p1"));
        first.Dispose();
        // The settings are read when the server starts.
        FleetLink Started(params string[] approvers)
        {
            settings.Fleet.Approvers = [.. approvers];
            return new FleetLink(settings.Fleet, Key("web1"), server, NullLogger<FleetLink>.Instance, owners: new OwnerDesk(settings, new AuditLog(Path.Combine(_folder.Path, "web1", "audit.jsonl"), _clock), _clock, Path.Combine(_folder.Path, "web1", "people.json")));
        }

        using var link = Started(ben.Line);
        Assert.That(server.Summary().NeedsOwner, Is.True);

        // The page offers only the passkeys that would do, and the server does not rely on that.
        var mode = new ServerRequest(ServerOperation.ChooseMode, "restart_service") { Text = "off" };
        var asked = await AskAsync(link, mode);
        Assert.That(asked.Keys, Has.Count.EqualTo(1));
        var refused = await link.HandleAsync(mode with { Number = asked.Number, Signature = ben.Sign(asked) }, default);
        Assert.That((refused.Status, refused.Message), Is.EqualTo((403, "With this passkey, you can approve and decline fixes on this server. Everything else is for its owners.")));
        // Another word in front of the same hash is another statement.
        var forged = asked with { Subject = "Approve:" + asked.Subject.Split(':')[1] };
        Assert.That((await link.HandleAsync(mode with { Number = asked.Number, Signature = ben.Sign(forged) }, default)).Status, Is.EqualTo(403));

        var approve = new ServerRequest(ServerOperation.Approve, "i1") { Proposal = "p1" };
        asked = await AskAsync(link, approve);
        Assert.That(asked.Keys, Has.Count.EqualTo(2));
        Assert.That((await link.HandleAsync(approve with { Number = asked.Number, Signature = ben.Sign(asked) }, default)).Status, Is.EqualTo(200));
        Assert.That(services.Restarted, Is.EqualTo(new[] { "nginx" }));

        // Taken off the list of the server.
        using var later = Started();
        asked = await AskAsync(later, mode);
        Assert.That((await later.HandleAsync(mode with { Number = asked.Number, Signature = ben.Sign(asked) }, default)).Message, Does.Contain("does not know the passkey"));
    }

    /// <summary>The server's list and the roles of the hub are two lists, which must say the same.</summary>
    [Test]
    public void Whoever_may_approve_may_sign_what_an_operator_may_do() =>
        Assert.That(OwnerKey.ForApprovers, Is.EquivalentTo(Enum.GetValues<ServerOperation>().Where(o => OwnerRequests.Of(new ServerRequest(o)) == Need.Owner && Quibbon.Accounts.Rights.For(o) <= Quibbon.Accounts.Role.Operator).Select(o => o.ToString())));

    /// <summary>Whoever adds an operation has to decide what it needs, and write it down here too.</summary>
    [Test]
    public void Every_operation_is_sorted()
    {
        Assert.That(Enum.GetValues<ServerOperation>().Where(o => OwnerRequests.Of(new ServerRequest(o)) == Need.Refused), Is.EqualTo(new[] { ServerOperation.ImportMemory }));
        Assert.That(Enum.GetValues<ServerOperation>().Where(o => OwnerRequests.Of(new ServerRequest(o)) == Need.Harmless), Is.EquivalentTo(new[] { ServerOperation.Ask, ServerOperation.Say, ServerOperation.AddNote, ServerOperation.RunAutomation, ServerOperation.Hide, ServerOperation.TestHardening }));
        Assert.That(Enum.GetValues<ServerOperation>().Where(o => OwnerRequests.Of(new ServerRequest(o)) == Need.Nothing), Is.EquivalentTo(new[]
        {
            ServerOperation.Summary, ServerOperation.State, ServerOperation.Incident, ServerOperation.Incidents, ServerOperation.Check, ServerOperation.SearchMemory, ServerOperation.ExportMemory, ServerOperation.Timeline, ServerOperation.Trends,
            ServerOperation.Week, ServerOperation.AttackDay, ServerOperation.LookAround, ServerOperation.Plan, ServerOperation.NextQuestion, ServerOperation.Answer,
            // Has a signature of its own, which the helper checks.
            ServerOperation.People,
        }));
        Assert.That(OwnerRequests.Of(new ServerRequest((ServerOperation)9999)), Is.EqualTo(Need.Refused));
        Assert.That((OwnerRequests.Of(new ServerRequest(ServerOperation.CleanMemory, "trial")), OwnerRequests.Of(new ServerRequest(ServerOperation.CleanMemory, "Trial"))), Is.EqualTo((Need.Nothing, Need.Owner)));
    }

    [Test]
    public async Task Any_command_stays_closed_to_a_hub_even_with_an_owner()
    {
        using var anna = new TestPasskey("anna");
        var (link, _, server, settings) = Owned(anna, new Proposal("p1", "run_command", Args.Of(("command", "true")), "r", "x", ""));
        using var __ = link;
        settings.Harness.AnyCommand.AllowFromHub = true;
        foreach (var request in new[] { new ServerRequest(ServerOperation.Approve, "i1") { Proposal = "p1" }, new ServerRequest(ServerOperation.Plan, "run_command"), new ServerRequest(ServerOperation.Execute, "run_command"), new ServerRequest(ServerOperation.ChooseMode, "run_command") { Text = "auto" } })
            Assert.That((await link.HandleAsync(request, default)).Status, Is.EqualTo(403), $"{request.Operation}");
        Assert.That((server.Summary().Actions.Select(a => a.Name), server.Summary().HubMayManage), Is.EqualTo((new[] { "restart_service" }, false)).Using<(IEnumerable<string>, bool), (IEnumerable<string>, bool)>((a, b) => a.Item1.SequenceEqual(b.Item1) && a.Item2 == b.Item2));
        await AskAsync(link, new ServerRequest(ServerOperation.Decline, "i1") { Proposal = "p1" });
    }

    [Test]
    public async Task Without_the_check_of_the_server_nothing_is_done()
    {
        using var anna = new TestPasskey("anna");
        var (server, services, settings) = Machine("web1", "nginx", "owner", Restart("p1"));
        settings.Fleet.Owners = [anna.Line];
        using var link = NewLink("web1", server, settings);
        Assert.That((await link.HandleAsync(new ServerRequest(ServerOperation.Approve, "i1") { Proposal = "p1" }, default)).Status, Is.EqualTo(403));
        Assert.That(services.Restarted, Is.Empty);
    }

    [Test]
    public async Task An_automation_is_shown_in_full_before_it_is_signed()
    {
        using var anna = new TestPasskey("anna");
        var (link, _, server, _) = Owned(anna);
        using var __ = link;
        var save = new ServerRequest(ServerOperation.SaveAutomation) { Text = """{"name":"Look","task":"Look at x.\nmayAct: false","everyMinutes":60,"mayAct":true}""" };
        var asked = await AskAsync(link, save);
        var lines = asked.Text.Split('\n');
        Assert.That(lines, Does.Contain("mayAct: true").And.Not.Contain("mayAct: false"), "a line break in a value makes no line of its own");
        Assert.That(lines, Does.Contain("everyMinutes: 60"));
        Assert.That((await link.HandleAsync(save with { Number = asked.Number, Signature = anna.Sign(asked) }, default)).Status, Is.EqualTo(204));
        Assert.That((await server.CallAsync(new ServerRequest(ServerOperation.State), default)).Json, Does.Contain("\"name\":\"Look\""));
    }

    [Test]
    public void What_is_signed_leaves_nothing_out()
    {
        var change = new WatchedChange
        {
            Services = ["nginx", "docker:shop"], Websites = [new WatchedSite("shop", "https://shop.example.com/", Service: "nginx")], Disks = [new WatchedDisk("/data") { Enabled = false }],
            Backups = [new WatchedBackup("db", "/srv/db") { Files = ["*.gz"] }], Attacks = new WatchedAttacks(false, []), Remove = ["service:ssh"], Anyway = true,
        };
        Assert.That(OwnerRequests.Lines(change, "isComplete", "isTrial").Split('\n'), Is.SupersetOf(new[]
        {
            "services: nginx", "services: docker:shop", "websites 1, name: shop", "websites 1, url: https://shop.example.com/", "websites 1, service: nginx", "disks 1, path: /data", "disks 1, enabled: false",
            "backups 1, path: /srv/db", "backups 1, files: *.gz", "attacks, on: false", "remove: service:ssh", "anyway: true",
        }));
        Assert.That(OwnerRequests.One("a\u2028b\r\n"), Does.Not.Contain("\n").And.Not.Contain("\r"));
    }

    [Test]
    public void Root_says_on_the_server_who_its_owners_are()
    {
        using var anna = new TestPasskey("anna");
        using var ben = new TestPasskey("ben");
        var path = Path.Combine(_folder.Path, "quibbon.json");
        var hub = Key("hub").Id;
        Assert.That((TrustCommand.Join(path, hub, manage: true, [anna.Line]), TrustCommand.Join(path, hub, manage: false, ["anna"]), TrustCommand.Join(path, hub, manage: false, [anna.Line, anna.Line]), TrustCommand.Join(path, "x", manage: false, [anna.Line])), Is.EqualTo((2, 2, 2, 2)));
        Assert.That(TrustCommand.HasHub(path), Is.False);
        Assert.That((TrustCommand.Join(path, hub, manage: false, [], [ben.Line]), TrustCommand.Join(path, hub, manage: false, [anna.Line], [anna.Line]), TrustCommand.Join(path, hub, manage: false, [anna.Line], ["ben"])), Is.EqualTo((2, 2, 2)));
        Assert.That(TrustCommand.Join(path, hub, manage: false, [anna.Line], [ben.Line]), Is.Zero);
        List<string?> Written(string list) => JsonDocument.Parse(File.ReadAllText(TrustCommand.FileFor(path))).RootElement.GetProperty("fleet").TryGetProperty(list, out var lines) ? [.. lines.EnumerateArray().Select(o => o.GetString())] : [];
        Assert.That((Written("owners").Single(), Written("approvers").Single()), Is.EqualTo((anna.Line, ben.Line)));
        Assert.That(TrustCommand.Join(path, hub, manage: false, [anna.Line, ben.Line]), Is.Zero);
        Assert.That(Written("approvers"), Is.Empty);
        List<string> With(string owner, params string[] approvers) => [.. SettingsCheck.Problems(new Settings { Fleet = { Hub = hub, Access = "owner", Owners = [owner], Approvers = [.. approvers] } }).Where(p => p.StartsWith("fleet", StringComparison.Ordinal))];
        Assert.That((With(anna.Line, ben.Line).Count, With(anna.Line, anna.Line).Count, With(anna.Line, "ben").Count), Is.EqualTo((0, 1, 1)));
        var fleet = JsonDocument.Parse(File.ReadAllText(TrustCommand.FileFor(path))).RootElement.GetProperty("fleet");
        Assert.That((fleet.GetProperty("access").GetString(), fleet.GetProperty("owners").EnumerateArray().Select(o => o.GetString()).ToList()), Is.EqualTo(("owner", new List<string?> { anna.Line, ben.Line })));
        // Joining again in the old way takes the owners away again.
        Assert.That(TrustCommand.Join(path, hub, manage: false), Is.Zero);
        Assert.That(File.ReadAllText(TrustCommand.FileFor(path)), Does.Not.Contain("owners"));

        List<string> Problems(params string[] owners) => [.. SettingsCheck.Problems(new Settings { Fleet = { Hub = hub, Access = "owner", Owners = [.. owners] } }).Where(p => p.StartsWith("fleet", StringComparison.Ordinal))];
        Assert.That((Problems(anna.Line, ben.Line).Count, Problems().Count, Problems("anna").Count, Problems(anna.Line, anna.Line).Count), Is.EqualTo((0, 1, 1, 1)));
        Assert.That(SettingsCheck.Problems(new Settings { Fleet = { ApprovalPage = "http://approve.example.com" } }), Has.Some.Contains("approvalPage"));
        Assert.That(new[] { "https://approve.quibbon.com", "https://quibbon.com", "http://localhost:5602", "https://a.b.example.org/x", "https://10.0.0.1" }.Select(p => OwnerDesk.DomainOf(new Uri(p))), Is.EqualTo(new[] { "quibbon.com", "quibbon.com", "localhost", "b.example.org", "10.0.0.1" }));
    }
}
