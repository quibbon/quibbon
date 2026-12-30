using System.Text.Json;
using Quibbon.Fleet;
using Quibbon.Tests;
using static Quibbon.ServerTests.TestServer;

namespace Quibbon.ServerTests;

/// <summary>A hub outside of the server, which may only pass on what an owner signed. The service and its helper run as on any server.</summary>
[Order(4)]
public class OwnerTests
{
    [Test]
    public async Task A_hub_needs_the_passkey_of_an_owner_on_a_real_server()
    {
        var folder = Directory.CreateTempSubdirectory("quibbon-hub-").FullName;
        using var anna = new TestPasskey("anna");
        using var ben = new TestPasskey("ben");
        using var eve = new TestPasskey("eve");
        using var hub = Identity.LoadOrCreate(Path.Combine(folder, "hub.pem"));
        const string Fleet = "/etc/quibbon/quibbon.fleet.json", Runs = "systemctl show -p MainPID --value nginx";
        await ShellAsync($"cp -p {Fleet} /root/fleet.json 2>/dev/null || true");
        try
        {
            Assert.That(await ShellAsync($"quibbon join-hub {hub.Id} --owner '{anna.Line}' --manage 2>&1 || echo refused"), Does.Contain("either --manage or --owner").And.EndsWith("refused"));
            Assert.That(await ShellAsync($"quibbon join-hub {hub.Id} --approver '{ben.Line}' 2>&1 || echo refused"), Does.Contain("at least one --owner").And.EndsWith("refused"));
            Assert.That(await ShellAsync($"quibbon join-hub {hub.Id} --owner '{anna.Line}' --approver '{ben.Line}'"), Does.Contain("only with the passkey of: anna").And.Contain("may only approve and decline fixes: ben"));
            // The page of the trial has another address than the usual one.
            await ShellAsync($"sed -i 's|\"access\": \"owner\"|\"access\": \"owner\", \"approvalPage\": \"{TestPasskey.Page}\"|' {Fleet} && quibbon restart");
            Assert.That(await ShellAsync($"stat -c '%U %G %a' {Fleet}; runuser -u quibbon -- sh -c 'echo x >>{Fleet}' 2>/dev/null || echo closed"), Is.EqualTo("root quibbon 640\nclosed"));
            var id = await ShellAsync("quibbon id | grep -oE '[0-9a-f]{64}' | head -n 1");

            using var link = await ConnectAsync(id, hub);
            var last = 0L;
            async Task<ServerResponse> AskAsync(ServerRequest request)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                await link.SendAsync(new LinkMessage(++last, request), limit.Token);
                while (true)
                    if (await link.ReceiveAsync(limit.Token) is { Response: { } response } message && message.Id == last) return response;
            }

            var plan = new ServerRequest(ServerOperation.Plan, "restart_service") { Arguments = new() { ["service"] = "nginx" } };
            var planned = await AskAsync(plan);
            Assert.That(planned.Status, Is.EqualTo(200), planned.Message);
            var run = plan with { Operation = ServerOperation.Execute, Text = JsonDocument.Parse(planned.Json).RootElement.GetProperty("preview").GetString()! };
            var before = await ShellAsync(Runs);

            var asked = (await AskAsync(run)).Read<ToSign>();
            Assert.That(asked.Text, Does.Contain("nginx"));
            Assert.That((await AskAsync(run with { Number = asked.Number, Signature = eve.Sign(asked) })).Message, Does.Contain("does not know the passkey"));
            Assert.That((await AskAsync(run with { Number = asked.Number, Signature = anna.Sign(asked with { Text = "Something nice." }) })).Message, Does.Contain("Something else"));
            Assert.That((await AskAsync(new ServerRequest(ServerOperation.Plan, "run_command") { Arguments = new() { ["command"] = "true" } })).Status, Is.EqualTo(403));
            Assert.That(await ShellAsync(Runs), Is.EqualTo(before), "nothing was signed for this server yet");

            var signed = run with { Number = asked.Number, Signature = anna.Sign(asked) };
            var done = await AskAsync(signed);
            Assert.That((done.Status, done.Json), Is.EqualTo((200, done.Json)), done.Message);
            Assert.That(done.Json, Does.Contain("\"succeeded\":true"));
            Assert.That(await ShellAsync(Runs), Is.Not.EqualTo(before));
            Assert.That((await AskAsync(signed)).Message, Does.Contain("used already"));

            // What only an owner may choose. The helper refuses the other one, whatever the hub thinks.
            var mode = new ServerRequest(ServerOperation.ChooseMode, "restart_service") { Text = "off" };
            asked = (await AskAsync(mode)).Read<ToSign>();
            Assert.That((await AskAsync(mode with { Number = asked.Number, Signature = ben.Sign(asked) })).Message, Does.Contain("Everything else is for its owners"));
            foreach (var wanted in new[] { "off", "ask" })
            {
                asked = (await AskAsync(mode with { Text = wanted })).Read<ToSign>();
                Assert.That((await AskAsync(mode with { Text = wanted, Number = asked.Number, Signature = anna.Sign(asked) })).IsOk, Is.True, wanted);
                Assert.That(await ShellAsync("cat /var/lib/quibbon/action-modes.json"), wanted == "off" ? Does.Contain("off") : Does.Not.Contain("off"));
            }

            Assert.That(await ShellAsync("grep owner_signed /var/lib/quibbon-helper/audit*.jsonl"), Does.Contain("\"anna\"").And.Contain("nginx").And.Not.Contain("eve"));
        }
        finally
        {
            await ShellAsync($"if [ -f /root/fleet.json ]; then cat /root/fleet.json >{Fleet}; quibbon restart; else quibbon leave-hub; fi");
            await KnownAsync();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The service may still be starting.</summary>
    private static async Task<Link> ConnectAsync(string id, Identity hub)
    {
        Link? link = null;
        var problem = "";
        await UntilAsync(async () =>
        {
            try
            {
                link = await LinkCaller.CallAsync(Peer.Parse($"{HubAddress}/{id}")!, hub, test: false, default);
            }
            catch (IOException e)
            {
                problem = e.Message;
            }

            return link is not null;
        }, () => Task.FromResult(problem));
        return link!;
    }
}
