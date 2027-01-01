using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Tests;

/// <summary>What people of clients decide with a passkey, and everything that must keep them from more.</summary>
public partial class FleetTests
{
    private const string FixText = "Restart the service bikes-shop, or start it if it is stopped.", OwnFix = "/api/servers/bikes/incidents/i1/proposals/p1";

    /// <summary>A server between the hub and the real one, so that something can happen at the worst moment.</summary>
    private sealed class Staged(IServer inner) : IServer
    {
        /// <summary>Before a request reaches the server. An answer replaces the one of the server.</summary>
        public Func<ServerRequest, ServerResponse?>? Before { get; set; }

        public async Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation) => Before?.Invoke(request) ?? await inner.CallAsync(request, cancellation);
    }

    private static Proposal FixOf(string id, string action, params (string, string)[] arguments) => new(id, action, Args.Of(arguments), "It is down.", FixText, "");

    private static bool IsText(JsonNode? node, string text) => (string?)node == text;

    /// <summary>Replaces the server "bikes" with one that has these proposals.</summary>
    private (Staged Server, FakeServices Services) Stage(Care care, params Proposal[] proposals) => StageAs(care, "bikes", proposals);

    private (Staged Server, FakeServices Services) StageAs(Care care, string name, params Proposal[] proposals)
    {
        var (server, services, _) = Machine($"staged-{Guid.NewGuid():N}", "bikes-shop", "manage", proposals.Length > 0 ? proposals : [FixOf("p1", "restart_service", ("service", "bikes-shop")), FixOf("p2", "restart_service", ("service", "bikes-shop"))]);
        var staged = new Staged(server);
        care.Hub.Put(new Member(name, staged, care.Hub.Find(name)!.Peer) { Summary = server.Summary(), LastSeen = _clock.Now });
        return (staged, services);
    }

    /// <param name="may">Whether an administrator lets this person approve.</param>
    private async Task<Visitor> JoinAsync(Care care, string name, Client client, bool may)
    {
        var visitor = await JoinAsync(care, name, client);
        Assert.That(Accounts.SetMayApprove(Accounts.FindByName(name)!.Id, may)!.MayApprove, Is.EqualTo(may));
        return visitor;
    }

    private static async Task<JsonNode?> ShownAsync(Visitor who, string fix)
    {
        using var response = await who.GetAsync(fix[..fix.IndexOf("/proposals/", StringComparison.Ordinal)]);
        if (!response.IsSuccessStatusCode) return new JsonObject { ["preview"] = FixText, ["estimate"] = "", ["reason"] = "r" };
        var proposal = (await response.Content.ReadFromJsonAsync<JsonNode>())!["proposals"]!.AsArray().FirstOrDefault(p => IsText(p!["id"], fix[(fix.LastIndexOf('/') + 1)..]));
        return new JsonObject { ["preview"] = proposal?["preview"]?.DeepClone(), ["estimate"] = proposal?["estimate"]?.DeepClone(), ["reason"] = proposal?["reason"]?.DeepClone() };
    }

    private static async Task<HttpResponseMessage> ConfirmAsync(Visitor who, string fix, string kind = "approve", JsonNode? shown = null) =>
        await who.PostAsync($"{fix}/confirm", new { kind, shown = shown ?? await ShownAsync(who, fix) });

    /// <summary>The body for the answer, signed for the question.</summary>
    private static async Task<JsonNode> SignedAsync(Visitor who, HttpResponseMessage asked, JsonNode? shown, Visitor.Passkey? key = null)
    {
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        var body = JsonSerializer.SerializeToNode(await who.SignAsync(asked, key))!;
        body["shown"] = shown?.DeepClone();
        return body;
    }

    private static async Task<(HttpStatusCode Status, string Text)> DecideAsync(Visitor who, string fix = OwnFix, string kind = "approve", Action? between = null)
    {
        var shown = await ShownAsync(who, fix);
        using var asked = await ConfirmAsync(who, fix, kind, shown);
        if (!asked.IsSuccessStatusCode) return (asked.StatusCode, await asked.Content.ReadAsStringAsync());
        var body = await SignedAsync(who, asked, shown);
        between?.Invoke();
        using var response = await who.PostAsync($"{fix}/{kind}", body);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Somebody_of_a_client_approves_a_fix_and_everybody_who_should_learns_of_it()
    {
        var care = await OpenForClientsAsync();
        var (_, services) = Stage(care);
        using var mia = await JoinAsync(care, "mia", care.Miller, may: true);
        using var max = await JoinAsync(care, "max", care.Miller);
        _announced.Texts.Clear();

        // The page says what it does, but only to the one who may decide.
        async Task<JsonArray> FixesAsync(Visitor who) => (await (await who.GetAsync("/api/servers/bikes/incidents/i1")).Content.ReadFromJsonAsync<JsonNode>())!["proposals"]!.AsArray();
        Assert.That((await FixesAsync(mia)).Select(p => (string?)p!["effect"]), Is.All.Contains("away for a moment"));
        Assert.That((await FixesAsync(max)).Select(p => (string?)p!["effect"]), Is.All.Null);
        Assert.That((await FixesAsync(mia)).Select(p => p!["whyNot"]), Is.All.Null);
        Assert.That((await FixesAsync(max)).Select(p => (string?)p!["whyNot"]), Is.All.StartsWith("Your account may only look."));
        var me = (await (await mia.GetAsync("/api/servers")).Content.ReadFromJsonAsync<JsonNode>())!["me"]!;
        Assert.That(((bool)me["mayApprove"]!, (string)me["role"]!), Is.EqualTo((true, "viewer")));

        var (status, text) = await DecideAsync(mia);
        Assert.That((status, services.Restarted), Is.EqualTo((HttpStatusCode.OK, new[] { "bikes-shop" })).UsingPropertiesComparer(), text);
        Assert.That(text, Does.Contain("\"succeeded\":true"));
        Assert.That(_announced.Texts.Single(), Does.Contain($"mia of the client {Miller} approved this on bikes: {FixText}").And.Contain("It worked: bikes-shop was restarted and is running."));
        Assert.That((await FixesAsync(max))[0]!["state"]!.ToString(), Is.EqualTo("succeeded"));

        Assert.That((await DecideAsync(mia, OwnFix.Replace("p1", "p2", StringComparison.Ordinal), "decline")).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((services.Restarted.Count, _announced.Texts.Count), Is.EqualTo((1, 2)));
        Assert.That(_announced.Texts[1], Does.Contain("declined this on bikes").And.Contain("Nothing was done on the server."));
        var decisions = AuditText.Split('\n').Where(l => l.Contains("client_deci", StringComparison.Ordinal)).ToList();
        Assert.That(decisions, Has.Count.EqualTo(4));
        Assert.That(decisions[0], Does.Contain("\"mia\"").And.Contain(Miller).And.Contain("bikes").And.Contain("restart_service").And.Contain("approved"));
        Assert.That(decisions[1], Does.Contain("client_decision_ended").And.Contain("It worked"));

        // One that fails is told as what it is.
        (_, services) = Stage(care);
        services.FailWith = "exit code 1";
        Assert.That((await DecideAsync(mia)).Text, Does.Contain("\"succeeded\":false"));
        Assert.That(_announced.Texts[^1], Does.Contain("It did not work: exit code 1"));
    }

    /// <summary>The routes for decisions, each as nobody, as a viewer and as somebody who may, on own, foreign and unknown servers.</summary>
    [Test]
    public async Task Decisions_are_only_for_who_may_and_only_on_own_servers()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller, may: true);
        using var max = await JoinAsync(care, "max", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones, may: true);
        using var stranger = new Visitor(care.Port);
        async Task<(HttpStatusCode, string)> TryAsync(Visitor who, string server, string route)
        {
            using var response = await who.PostAsync($"/api/servers/{server}/incidents/i1/proposals/p1/{route}", new { kind = "approve", shown = new { preview = $"Restart the service {server}, or start it if it is stopped.", estimate = "", reason = "r" } });
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        string[] foreign = ["law", "ours", "local", "fleet", "LAW", "%6Caw", "nowhere"];
        foreach (var route in new[] { "confirm", "approve", "decline" })
        {
            foreach (var server in new[] { "bikes" }.Concat(foreign))
            {
                Assert.That(await TryAsync(stranger, server, route), Is.EqualTo((HttpStatusCode.Unauthorized, "")), $"{route} {server}");
                var asViewer = await TryAsync(max, server, route);
                Assert.That(asViewer, Is.EqualTo(await TryAsync(max, "nowhere", route)), $"{route} {server}");
                Assert.That(asViewer.Item1, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            var none = await TryAsync(mia, "nowhere", route);
            Assert.That(none.Item1, Is.EqualTo(HttpStatusCode.NotFound));
            foreach (var server in foreign) Assert.That(await TryAsync(mia, server, route), Is.EqualTo(none), $"{route} {server}");
            Assert.That(await TryAsync(jo, "bikes", route), Is.EqualTo(none), "somebody of another client who may approve there");
        }

        // The question of one client is nothing for a server of another.
        Assert.That((await DecideAsync(jo, OwnFix)).Status, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await DecideAsync(jo, OwnFix.Replace("bikes", "law", StringComparison.Ordinal))).Status, Is.EqualTo(HttpStatusCode.OK));

        // On the dashboard of the team, the right is worth nothing.
        using var there = await SignInAsync(care.Dashboard, "eva", care.Miller);
        Accounts.SetMayApprove(Accounts.FindByName("eva")!.Id, true);
        foreach (var kind in new[] { "approve", "decline" }) Assert.That(await PostAsync(there, $"{OwnFix}/{kind}"), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(((bool)(await ReadAsync(there, "/api/me"))["mayApprove"]!, await there.GetStringAsync("/api/servers/bikes/incidents/i1")), Is.EqualTo((false, await there.GetStringAsync("/api/servers/bikes/incidents/i1"))));
        Assert.That(await there.GetStringAsync("/api/servers/bikes/incidents/i1"), Does.Not.Contain("\"effect\""));

        // And nothing else came with it.
        foreach (var path in new[] { "/api/servers/bikes/incidents", "/api/servers/bikes/incidents/i1/messages" }) Assert.That((await mia.PostAsync(path, new { text = "x" })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), path);
        foreach (var path in new[] { "/api/servers/bikes/changes/x/undo", "/api/servers/bikes/notes", "/api/servers/bikes/incidents/ignore", "/api/servers/bikes/automations", "/api/servers/bikes/incidents/i1/block", "/api/accounts" }) Assert.That((await mia.PostAsync(path, new { text = "x" })).StatusCode, Is.AnyOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed), path);
    }

    /// <summary>Every kind of action in the program. A new one has to be named here, and is for the team until somebody puts it in the list.</summary>
    [Test]
    public void Every_action_that_exists_is_for_the_team_except_three()
    {
        // Those without a name here get it from settings or a kit, and those of a hub from its servers.
        var known = new Dictionary<string, string>
        {
            ["RestartServiceAction"] = "restart_service", ["StartServiceAction"] = "start_service", ["ReloadServiceAction"] = "reload_service",
            ["StopServiceAction"] = "stop_service", ["RestartFailedUnitAction"] = "restart_failed_unit", ["AnyCommandAction"] = "run_command", ["ChangeAppSettingAction"] = "change_app_setting", ["CleanDiskAction"] = "clean_disk",
            ["BlockAddressAction"] = "block_address", ["BlockRangeAction"] = "block_range", ["InstallSecurityUpdatesAction"] = "install_security_updates", ["InstallWindowsUpdatesAction"] = "install_security_updates", ["StartFailedOnWindowsAction"] = "restart_failed_unit", ["RestartAppPoolAction"] = "restart_app_pool", ["RebootServerAction"] = "reboot_server", ["EndProcessAction"] = "end_process",
            ["RunBackupAction"] = "run_backup", ["TrimContainerLogAction"] = "trim_container_log", ["RenewCertificateAction"] = "renew_certificate", ["UpdateContainerAction"] = "update_container", ["AcceptChangeAction"] = "accept_change", ["AcceptFindingAction"] = "accept_finding",
            ["LockAccountAction"] = "lock_account", ["DisableKeyAction"] = "disable_ssh_key", ["EndSessionAction"] = "end_session", ["ClosePortAction"] = "close_port", ["IsolateContainerAction"] = "isolate_container",
            ["CustomCommandAction"] = "", ["KitServerAction"] = "", ["FleetAction"] = "",
        };
        var types = new[] { typeof(IServerAction).Assembly, typeof(Hub).Assembly }.SelectMany(a => a.GetTypes()).Where(t => t is { IsAbstract: false, IsInterface: false } && t.IsAssignableTo(typeof(IServerAction))).ToList();
        Assert.That(types.Select(t => t.Name), Is.EquivalentTo(known.Keys));
        foreach (var type in types.Where(t => known[t.Name].Length > 0))
            Assert.That(((IServerAction)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type)).Name, Is.EqualTo(known[type.Name]), type.Name);

        static bool IsOpen(string action, params (string, string)[] arguments) => ClientFixes.EffectOf(FixOf("p", action, arguments)) is not null;
        Assert.That(known.Values.Append("deploy_shop").Append("postgres_end_idle").Where(a => IsOpen(a, ("service", "shop"))), Is.EquivalentTo(new[] { "restart_service", "start_service", "reload_service" }));
        Assert.That(ClientFixes.Effects.Keys, Is.EquivalentTo(new[] { "restart_service", "start_service", "reload_service" }));

        // Only for one service, and not for one on which more depends.
        foreach (var service in new[] { "nginx", "docker:shop-web", "postgresql@16-main", "shop.service", "MSSQL$SHOP" }) Assert.That(IsOpen("restart_service", ("service", service)), Is.True, service);
        foreach (var service in new[] { "docker", "docker.service", "Docker", "containerd", "ssh", "sshd.service", "quibbon", "quibbon-helper", "tailscaled", "wg-quick@wg0", "NetworkManager", "systemd-networkd", "ufw", "crowdsec", "multi-user.target", "ssh.socket", "com.docker.service", "TermService", "", "--now", "a/b", "docker:" })
            Assert.That(IsOpen("restart_service", ("service", service)), Is.False, service);
        Assert.That((IsOpen("restart_service"), IsOpen("restart_service", ("unit", "nginx")), IsOpen("restart_service", ("service", "nginx"), ("then", "x")), IsOpen("Restart_Service", ("service", "nginx"))), Is.EqualTo((false, false, false, false)));
    }

    [Test]
    public async Task What_is_not_in_the_list_stays_with_the_team()
    {
        var care = await OpenForClientsAsync();
        var (_, services) = Stage(care, FixOf("p1", "run_command", ("command", "id")), FixOf("p2", "clean_disk", ("target", "logs")), FixOf("p3", "restart_service", ("service", "docker")), FixOf("p4", "restart_service", ("service", "bikes-shop")));
        using var mia = await JoinAsync(care, "mia", care.Miller, may: true);
        var fixes = (await (await mia.GetAsync("/api/servers/bikes/incidents/i1")).Content.ReadFromJsonAsync<JsonNode>())!["proposals"]!.AsArray();
        Assert.That(fixes.Where(p => p!["effect"] is not null).Select(p => (string)p!["id"]!), Is.EqualTo(new[] { "p4" }));
        Assert.That(fixes.Where(p => (string?)p!["whyNot"] == "The people who look after your servers decide on this kind of fix.").Select(p => (string)p!["id"]!), Is.EqualTo(new[] { "p1", "p2", "p3" }));
        foreach (var id in new[] { "p1", "p2", "p3" })
            foreach (var kind in new[] { "approve", "decline" })
            {
                var fix = OwnFix.Replace("p1", id, StringComparison.Ordinal);
                var (status, text) = await DecideAsync(mia, fix, kind);
                Assert.That((status, text), Is.EqualTo((HttpStatusCode.Forbidden, text)), $"{id} {kind}");
                Assert.That(text, Does.Contain("The people who look after your servers decide this."));
                // Also without asking first, with a signature for something that is allowed.
                var other = OwnFix.Replace("p1", "p4", StringComparison.Ordinal);
                var body = await SignedAsync(mia, await ConfirmAsync(mia, other, kind), await ShownAsync(mia, fix));
                Assert.That((await mia.PostAsync($"{fix}/{kind}", body)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{id} {kind}");
            }

        Assert.That(services.Restarted, Is.Empty);
        Assert.That((await (await mia.PostAsync($"{OwnFix}/confirm", new { kind = "undo" })).Content.ReadAsStringAsync(), (await mia.PostAsync($"{OwnFix}/confirm", new { kind = "undo" })).StatusCode), Is.EqualTo(("", HttpStatusCode.BadRequest)));
    }

    /// <summary>Between the question and the signature, and in the last moment before the server is told, anything can change.</summary>
    [Test]
    public async Task Nothing_runs_when_something_changed_in_between_and_the_page_says_why()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller, may: true);
        var id = Accounts.FindByName("mia")!.Id;
        async Task<string> RefusedAsync(HttpStatusCode expected, Action<Staged> change, Action? back = null, bool atLast = false)
        {
            var (server, services) = Stage(care);
            _announced.Texts.Clear();
            var (status, text) = await DecideAsync(mia, between: () =>
            {
                if (!atLast) change(server);
                else server.Before = request =>
                {
                    // While the hub reads the proposal for the last time.
                    if (request.Operation == ServerOperation.Incident) change(server);
                    return null;
                };
            });
            back?.Invoke();
            Assert.That((status, services.Restarted.Count, _announced.Texts.Count(t => t.Contains("approved", StringComparison.Ordinal))), Is.EqualTo((expected, 0, 0)), text);
            return text;
        }

        // Another text, estimate, reason or target under the same number.
        foreach (var other in new[] { ("preview", "Restart everything."), ("estimate", "It takes an hour."), ("reason", "Because.") })
            Assert.That(await RefusedAsync(HttpStatusCode.Conflict, s => s.Before = Rewritten(s, p => p[other.Item1] = other.Item2)), Does.Contain("has changed"), other.Item1);
        Assert.That(await RefusedAsync(HttpStatusCode.Forbidden, s => s.Before = Rewritten(s, p => p["arguments"]!["service"] = "other-shop")), Does.Contain("did not confirm this"), "the text is the same, and the target is not");
        foreach (var state in new[] { "declined", "running", "succeeded", "failed" })
            Assert.That(await RefusedAsync(HttpStatusCode.Conflict, s => s.Before = Rewritten(s, p => p["state"] = state)), Does.Contain("Somebody else decided this already"), state);
        Assert.That(await RefusedAsync(HttpStatusCode.Conflict, s => s.Before = Rewritten(s, p => p["state"] = "expired")), Does.Contain("not offered any more"));
        Assert.That(await RefusedAsync(HttpStatusCode.Conflict, s => s.Before = Rewritten(s, p => p["id"] = "p9")), Does.Contain("not waiting any more"));
        Assert.That(await RefusedAsync(HttpStatusCode.ServiceUnavailable, s => s.Before = _ => new ServerResponse(ServerResponse.NotConnected, Message: "bikes is not connected.")), Does.Contain("not connected"));

        foreach (var atLast in new[] { false, true })
        {
            Assert.That(await RefusedAsync(HttpStatusCode.Forbidden, _ => Accounts.SetMayApprove(id, false), () => Accounts.SetMayApprove(id, true), atLast), Does.Contain("Your account may not decide"));
            Assert.That(await RefusedAsync(HttpStatusCode.Forbidden, _ => Clients.SetLimits(care.Miller.Id, null, null, Clients.Today.AddDays(-1)), () => Clients.SetLimits(care.Miller.Id, null, null, null), atLast), Does.Contain("Your access has ended"));
            Assert.That(await RefusedAsync(HttpStatusCode.NotFound, _ => care.Hub.SetClient("bikes", null), () => care.Hub.SetClient("bikes", care.Miller), atLast), Does.Contain("no such server"));
            Assert.That(await RefusedAsync(HttpStatusCode.NotFound, _ => { care.Hub.SetClient("bikes", null); care.Hub.SetClient("bikes", care.Jones); }, () => { care.Hub.SetClient("bikes", null); care.Hub.SetClient("bikes", care.Miller); }, atLast), Does.Contain("no such server"));
        }

        // The next one goes through, so nothing of this stayed.
        var (_, last) = Stage(care);
        Assert.That(((await DecideAsync(mia)).Status, last.Restarted.Count), Is.EqualTo((HttpStatusCode.OK, 1)));
        // And with a new link, the sign-in and its questions are over at once.
        Stage(care);
        Assert.That((await DecideAsync(mia, between: () => Accounts.Invite(id))).Status, Is.EqualTo(HttpStatusCode.Unauthorized));

        static Func<ServerRequest, ServerResponse?> Rewritten(Staged server, Action<JsonNode> change) => request =>
        {
            if (request.Operation != ServerOperation.Incident) return null;
            var again = server.Before;
            server.Before = null;
            var json = JsonNode.Parse(server.CallAsync(request, default).GetAwaiter().GetResult().Json)!;
            server.Before = again;
            change(json["proposals"]![0]!);
            return new ServerResponse(200, json.ToJsonString());
        };
    }

    [Test]
    public async Task A_confirmation_is_good_once_for_one_person_one_fix_and_one_choice()
    {
        var care = await OpenForClientsAsync();
        var (_, services) = Stage(care);
        using var mia = await JoinAsync(care, "mia", care.Miller, may: true);
        using var max = await JoinAsync(care, "max", care.Miller, may: true);
        var shown = await ShownAsync(mia, OwnFix);
        var second = OwnFix.Replace("p1", "p2", StringComparison.Ordinal);
        async Task<HttpStatusCode> SendAsync(Visitor who, string to, JsonNode body) => (await who.PostAsync(to, body)).StatusCode;
        async Task<JsonNode> FreshAsync(string fix = OwnFix, string kind = "approve") => await SignedAsync(mia, await ConfirmAsync(mia, fix, kind), await ShownAsync(mia, fix));

        Assert.That(await SendAsync(mia, $"{OwnFix}/approve", new JsonObject { ["shown"] = shown!.DeepClone() }), Is.EqualTo(HttpStatusCode.Forbidden), "without a signature");
        Assert.That(await SendAsync(mia, $"{OwnFix}/approve", await FreshAsync(kind: "decline")), Is.EqualTo(HttpStatusCode.Forbidden), "signed for declining");
        Assert.That(await SendAsync(mia, $"{OwnFix}/decline", await FreshAsync()), Is.EqualTo(HttpStatusCode.Forbidden), "signed for approving");
        var ofSecond = await FreshAsync(second);
        ofSecond["shown"] = shown.DeepClone();
        Assert.That(await SendAsync(mia, $"{OwnFix}/approve", ofSecond), Is.EqualTo(HttpStatusCode.Forbidden), "signed for another fix");
        // The same fix with the same words, for another problem and on another server of the same client.
        var (one, _) = Stage(care);
        var (two, ofTwo) = StageAs(care, "law", FixOf("p1", "restart_service", ("service", "bikes-shop")));
        care.Hub.SetClient("law", null);
        Assert.That(care.Hub.SetClient("law", care.Miller), Is.True);
        one.Before = request => request is { Operation: ServerOperation.Incident, Name: "i2" } ? one.CallAsync(new ServerRequest(ServerOperation.Incident, "i1"), default).GetAwaiter().GetResult() : null;
        shown = await ShownAsync(mia, OwnFix);
        foreach (var fix in new[] { OwnFix.Replace("i1", "i2", StringComparison.Ordinal), OwnFix.Replace("bikes", "law", StringComparison.Ordinal) })
        {
            using var elsewhere = await ConfirmAsync(mia, fix, "approve", shown);
            Assert.That(await SendAsync(mia, $"{OwnFix}/approve", await SignedAsync(mia, elsewhere, shown)), Is.EqualTo(HttpStatusCode.Forbidden), fix);
        }

        Assert.That(ofTwo.Restarted, Is.Empty);
        (_, services) = Stage(care);
        Assert.That(await SendAsync(max, $"{OwnFix}/approve", await FreshAsync()), Is.EqualTo(HttpStatusCode.Forbidden), "sent by somebody else");
        Assert.That(await SendAsync(mia, $"{OwnFix}/approve", await SignedAsync(mia, await ConfirmAsync(mia, OwnFix), shown, max.Own)), Is.EqualTo(HttpStatusCode.Forbidden), "signed by somebody else");
        var swapped = await FreshAsync();
        swapped["ticket"] = (await FreshAsync())["ticket"]!.DeepClone();
        Assert.That(await SendAsync(mia, $"{OwnFix}/approve", swapped), Is.EqualTo(HttpStatusCode.Forbidden), "with the ticket of another question");
        mia.LooksAtFace = false;
        Assert.That(await SendAsync(mia, $"{OwnFix}/approve", await FreshAsync()), Is.EqualTo(HttpStatusCode.Forbidden), "without the face, finger or screen lock");
        mia.LooksAtFace = true;

        // Signatures for something else are nothing here, and those from here nothing there.
        foreach (var (path, body) in new (string, object)[] { ("/api/client/ask", new { }), ("/api/me/ai-key/ask", new { remove = false }), ("/api/me/ai-key/ask", new { remove = true }), ("/api/me/passkeys/ask", new { }) })
            Assert.That(await SendAsync(mia, $"{OwnFix}/approve", await SignedAsync(mia, await mia.PostAsync(path, body), shown)), Is.EqualTo(HttpStatusCode.Forbidden), path);
        Assert.That(await SendAsync(mia, "/api/client/sign-in", await FreshAsync()), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await SendAsync(mia, "/api/me/passkeys/confirm", await FreshAsync()), Is.EqualTo(HttpStatusCode.Forbidden));
        var key = await FreshAsync();
        key["key"] = AnthropicReceiver.Key('q');
        Assert.That((await SendAsync(mia, "/api/me/ai-key", key), await SendAsync(mia, "/api/me/ai-key/remove", await FreshAsync())), Is.EqualTo((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)));

        var late = await FreshAsync();
        _clock.Now += TimeSpan.FromSeconds(121);
        Assert.That(await SendAsync(mia, $"{OwnFix}/approve", late), Is.EqualTo(HttpStatusCode.Forbidden), "too late");
        Assert.That(services.Restarted, Is.Empty);

        // The hub never asks about something that was not shown, or shown in another way.
        foreach (var wrong in new[] { null, new JsonObject { ["preview"] = FixText, ["estimate"] = "", ["reason"] = "Something nicer" }, new JsonObject { ["preview"] = FixText } })
            Assert.That((await mia.PostAsync($"{OwnFix}/confirm", new { kind = "approve", shown = wrong })).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

        // Once, also when the server would take it again.
        var used = await FreshAsync();
        Assert.That((await SendAsync(mia, $"{OwnFix}/approve", used), services.Restarted.Count), Is.EqualTo((HttpStatusCode.OK, 1)));
        var (_, again) = Stage(care);
        Assert.That((await SendAsync(mia, $"{OwnFix}/approve", used), again.Restarted.Count), Is.EqualTo((HttpStatusCode.Forbidden, 0)));
    }

    [Test]
    public async Task Two_approvals_at_the_same_time_run_it_once()
    {
        var care = await OpenForClientsAsync();
        var (_, services) = Stage(care);
        using var mia = await JoinAsync(care, "mia", care.Miller, may: true);
        using var max = await JoinAsync(care, "max", care.Miller, may: true);
        var shown = await ShownAsync(mia, OwnFix);
        var signed = new List<(Visitor, JsonNode)>();
        foreach (var who in new[] { mia, max, mia, max }) signed.Add((who, await SignedAsync(who, await ConfirmAsync(who, OwnFix, "approve", shown), shown)));
        _announced.Texts.Clear();
        var answers = await Task.WhenAll(signed.Select(s => s.Item1.PostAsync($"{OwnFix}/approve", s.Item2)));
        Assert.That(answers.Select(a => a.StatusCode).Order(), Is.EqualTo(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.Conflict, HttpStatusCode.Conflict }));
        Assert.That(await answers.First(a => a.StatusCode == HttpStatusCode.Conflict).Content.ReadAsStringAsync(), Does.Contain("Somebody else decided this already"));
        Assert.That((services.Restarted.Count, _announced.Texts.Count), Is.EqualTo((1, 1)));
    }

    /// <summary>With real connections: one server that may be changed, one in a dry run, and one that the hub may only look at.</summary>
    [Test]
    public async Task A_server_keeps_its_own_limits_and_the_log_names_the_person()
    {
        var care = await OpenForClientsAsync();
        await StartHubAsync(care.Hub);
        var all = new Dictionary<string, FakeServices>();
        foreach (var (name, access, isDry) in new[] { ("open", "manage", false), ("dry", "manage", true), ("closed", "view", false) })
        {
            var (server, services, settings) = Machine(name, "bikes-shop", access, FixOf("p1", "restart_service", ("service", "bikes-shop")));
            settings.Harness.DryRun = isDry;
            await ConnectAsync(care.Hub, name, server, settings);
            all[name] = services;
            await UntilAsync(() => care.Hub.Find(name) is { Server: RemoteServer { IsConnected: true } });
            care.Hub.Find(name)!.Summary = server.Summary();
            Assert.That(care.Hub.SetClient(name, care.Miller), Is.True);
        }

        using var mia = await JoinAsync(care, "mia", care.Miller, may: true);
        string On(string server) => OwnFix.Replace("bikes", server, StringComparison.Ordinal);

        var (status, text) = await DecideAsync(mia, On("closed"));
        Assert.That((status, all["closed"].Restarted.Count), Is.EqualTo((HttpStatusCode.Forbidden, 0)));
        Assert.That(text, Does.Contain("This server cannot be changed from here."));
        Assert.That(await (await mia.GetAsync("/api/servers/closed/incidents/i1")).Content.ReadAsStringAsync(), Does.Not.Contain("\"effect\"").And.Contain("This server cannot be changed from here."));

        (status, text) = await DecideAsync(mia, On("dry"));
        Assert.That((status, all["dry"].Restarted.Count), Is.EqualTo((HttpStatusCode.OK, 0)), text);
        Assert.That(text, Does.Contain("ry run"));
        Assert.That((await DecideAsync(mia, On("open"))).Status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(all["open"].Restarted, Is.EqualTo(new[] { "bikes-shop" }));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "open", "audit.jsonl")), Does.Contain("the hub (mia)"));

        using var max = await JoinAsync(care, "max", care.Miller);
        var log = (await (await max.GetAsync("/api/me/log")).Content.ReadFromJsonAsync<JsonNode>())!["entries"]!.AsArray();
        var entry = log.Single(e => IsText(e!["server"], "open") && ((string)e["what"]!).StartsWith("approved", StringComparison.Ordinal))!;
        Assert.That(((string)entry["by"]!, (string)entry["what"]!, (bool)entry["isTeam"]!), Is.EqualTo(("mia", $"approved an action: {FixText} It worked.", false)));
    }

    [Test]
    public async Task Only_an_administrator_lets_somebody_approve()
    {
        var care = await OpenForClientsAsync();
        using var owner = await SignInWithTokenAsync(care.Dashboard);
        using var ben = await SignInAsync(care.Dashboard, "ben", Role.Operator);
        using var mia = await JoinAsync(care, "mia", care.Miller);
        var account = Accounts.FindByName("mia")!;
        Assert.That(account.MayApprove, Is.False);
        var path = $"/api/accounts/{account.Id}/approve";
        Assert.That((await PostAsync(ben, path, new { may = true }), (await mia.PostAsync(path, new { may = true })).StatusCode), Is.EqualTo((HttpStatusCode.Forbidden, HttpStatusCode.NotFound)));
        // The dashboard of this test does not know the address for clients, where alone the right counts.
        Assert.That(await PostAsync(owner, path, new { may = true }), Is.EqualTo(HttpStatusCode.Conflict));
        _running.OfType<Microsoft.AspNetCore.Builder.WebApplication>().Single().Services.GetRequiredService<Settings>().ClientAccess.Url = care.Settings.ClientAccess.Url;
        Assert.That((await DecideAsync(mia)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        _announced.Texts.Clear();
        Assert.That(await PostAsync(owner, path, new { may = true }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(_announced.Texts.Single(), Does.Contain("let mia approve fixes"));
        Assert.That((await ReadAsync(owner, "/api/accounts"))["accounts"]!.AsArray().Single(a => IsText(a!["name"], "mia"))!["mayApprove"]!.GetValue<bool>(), Is.True);
        // At once, with the same sign-in, in both directions.
        Assert.That((await (await ConfirmAsync(mia, OwnFix)).Content.ReadAsStringAsync()), Does.Contain("ticket"));
        Assert.That(await PostAsync(owner, path, new { may = false }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await DecideAsync(mia)).Status, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await PostAsync(owner, $"/api/accounts/{Accounts.FindByName("ben")!.Id}/approve", new { may = true }), await PostAsync(owner, "/api/accounts/0123/approve", new { may = true })), Is.EqualTo((HttpStatusCode.BadRequest, HttpStatusCode.NotFound)));
    }

    /// <summary>An older version reads the same file and finds a viewer. A right that somebody writes into the file of the team is none.</summary>
    [Test]
    public void The_right_is_kept_beside_the_role()
    {
        var path = Path.Combine(_folder.Path, "kept.json");
        var client = Clients.Add(Miller);
        using (var book = new AccountBook(path, _clock))
        {
            book.Add("anna", Role.Operator);
            var mia = book.Add("mia", Role.Viewer, client.Id).Account;
            Assert.That(book.SetMayApprove(mia.Id, true), Has.Property("Role").EqualTo(Role.Viewer));
            Assert.That(() => book.SetMayApprove(book.FindByName("anna")!.Id, true), Throws.TypeOf<RejectedException>());
        }

        var ofClients = Path.ChangeExtension(path, ".clients.json");
        var written = JsonNode.Parse(File.ReadAllText(ofClients))![0]!;
        Assert.That(((string)written["role"]!, (bool)written["mayApprove"]!), Is.EqualTo(("Viewer", true)));
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"mayApprove\":false", "\"mayApprove\":true", StringComparison.Ordinal).Replace("\"mayApprove\": false", "\"mayApprove\": true", StringComparison.Ordinal));
        using var again = new AccountBook(path, _clock);
        Assert.That((File.ReadAllText(path).Contains("true", StringComparison.Ordinal), again.FindByName("anna")!.MayApprove, again.FindByName("mia")!.MayApprove), Is.EqualTo((true, false, true)));
        // From before there was such a right.
        written.AsObject().Remove("mayApprove");
        File.WriteAllText(ofClients, new JsonArray(written.DeepClone()).ToJsonString());
        using var old = new AccountBook(path, _clock);
        Assert.That(old.FindByName("mia")!.MayApprove, Is.False);
    }
}
