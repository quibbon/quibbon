using System.Text.Json;
using Quibbon.Fleet;
using Quibbon.Owners;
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

            // Anna lets ben decide everything, and leaves the list herself. The server heard of both only over the hub.
            async Task<ServerResponse> GiveAsync(PeopleList list, TestPasskey by) =>
                await AskAsync(new ServerRequest(ServerOperation.People) { Text = JsonSerializer.Serialize(new SignedPeople(list, [by.Sign(list)]), Incidents.IncidentStore.Json) });
            var people = new PeopleList("team1", 4, PeopleList.Write([ben.Key()]));
            Assert.That((await GiveAsync(people, eve)).IsOk, Is.False);
            Assert.That((await GiveAsync(people, ben)).IsOk, Is.False, "he may only approve so far");
            var given = await GiveAsync(people, anna);
            Assert.That((given.IsOk, given.Json), Is.EqualTo((true, "{\"version\":4}")), given.Message);
            Assert.That((await GiveAsync(people with { Version = 3, Text = PeopleList.Write([anna.Key()]) }, ben)).IsOk, Is.False, "an older list");
            asked = (await AskAsync(mode)).Read<ToSign>();
            Assert.That((await AskAsync(mode with { Number = asked.Number, Signature = anna.Sign(asked) })).Message, Does.Contain("does not know the passkey"));
            asked = (await AskAsync(mode with { Text = "ask" })).Read<ToSign>();
            Assert.That((await AskAsync(mode with { Text = "ask", Number = asked.Number, Signature = ben.Sign(asked) })).IsOk, Is.True);
            Assert.That(await ShellAsync("stat -c '%U %a' /var/lib/quibbon-helper/people.json; runuser -u quibbon -- sh -c 'echo x >>/var/lib/quibbon-helper/people.json' 2>/dev/null || echo closed"), Is.EqualTo("root 600\nclosed"));

            Assert.That(await ShellAsync("grep owner_signed /var/lib/quibbon-helper/audit*.jsonl"), Does.Contain("\"anna\"").And.Contain("nginx").And.Not.Contain("eve"));
        }
        finally
        {
            await ShellAsync($"if [ -f /root/fleet.json ]; then cat /root/fleet.json >{Fleet}; quibbon restart; else quibbon leave-hub; fi");
            await KnownAsync();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>What the approval page shows for a server that has Quibbon already. The page for clients is a web server of this machine here.</summary>
    [Test]
    public async Task The_command_of_the_approval_page_joins_and_adds_a_real_server()
    {
        var folder = Directory.CreateTempSubdirectory("quibbon-hub-").FullName;
        using var anna = new TestPasskey("anna");
        using var hub = Identity.LoadOrCreate(Path.Combine(folder, "hub.pem"));
        const string Fleet = "/etc/quibbon/quibbon.fleet.json", Settings = "/etc/quibbon/quibbon.json", Site = "/etc/nginx/conf.d/quibbon-app.conf";
        await ShellAsync($"cp -p {Settings} /root/quibbon.json; cp -p {Fleet} /root/fleet.json 2>/dev/null || rm -f /root/fleet.json");
        try
        {
            await ShellAsync($$"""
                set -e
                openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj /CN=app.example.test -addext subjectAltName=DNS:app.example.test -keyout /root/app.key -out /usr/local/share/ca-certificates/app-example.crt 2>/dev/null
                update-ca-certificates >/dev/null 2>&1
                echo '127.0.0.1 app.example.test' >>/etc/hosts
                cat >{{Site}} <<'END'
                log_format asked escape=none '$request_body';
                server {
                    listen 127.0.0.1:8444;
                    default_type application/json;
                    return 200 '{"name":"web1"}';
                }
                server {
                    listen 127.0.0.1:8443 ssl;
                    server_name app.example.test;
                    ssl_certificate /usr/local/share/ca-certificates/app-example.crt;
                    ssl_certificate_key /root/app.key;
                    default_type application/json;
                    location = /api/client/server {
                        if ($http_origin != "https://app.example.test:8443") { return 400 '{}'; }
                        access_log /root/asked.log asked;
                        proxy_pass http://127.0.0.1:8444;
                    }
                }
                END
                nginx -t 2>/dev/null
                systemctl reload nginx
                sed -i 's/"dryRun": *false/"dryRun": true/' {{Settings}}
                """.ReplaceLineEndings("\n"));
            var code = new string('a', 32);
            string Command(string port) => $"quibbon join-hub {hub.Id} --owner '{anna.Line}' --list 3 --act --link 'https://app.example.test:{port}/#server/{code}' 2>&1 && echo fine || echo failed";
            Assert.That(await ShellAsync(Command("8443")), Does.Contain("What they approve is really done").And.Contain("added as web1").And.EndsWith("fine"));
            Assert.That(await ShellAsync("cat /root/asked.log"), Does.Contain($"\"owners\":[\"{anna.Line.Split('=')[1].Split('.')[0]}\"]"), "the page adds it only to the client of this owner");
            Assert.That(await ShellAsync($"grep -c '\"firstList\": 3' {Fleet}; grep -oE '\"dryRun\": *[a-z]+' {Settings}; systemctl is-active quibbon"), Is.EqualTo("1\n\"dryRun\": false\nactive"));
            Assert.That(await ShellAsync($"stat -c '%U %G %a' {Settings} /root/quibbon.json | uniq | wc -l"), Is.EqualTo("1"), "the rights of the settings stay");
            // The installer takes the same, also when Quibbon is there already.
            Assert.That(await ShellAsync($"sh /root/quibbon/install.sh --yes --hub {hub.Id} --owner '{anna.Line}' --list 4 --act --link 'https://app.example.test:8443/#server/{code}' 2>&1 || true"), Does.Contain("added as web1"));
            Assert.That(await ShellAsync($"grep -c '\"firstList\": 4' {Fleet}"), Is.EqualTo("1"));
            Assert.That(await ShellAsync($"sh /root/quibbon/install.sh --yes --hub {hub.Id} --act 2>&1 || echo refused"), Does.Contain("only work together with --owner").And.EndsWith("refused"));
            // Nobody answers there. It is joined, and says that the rest is missing.
            Assert.That(await ShellAsync(Command("9")), Does.Contain("could not be reached").And.Contain("Run the same command again").And.EndsWith("failed"));
        }
        finally
        {
            await ShellAsync($"rm -f {Site} /root/asked.log /root/app.key /usr/local/share/ca-certificates/app-example.crt; update-ca-certificates --fresh >/dev/null 2>&1; grep -v app.example.test /etc/hosts >/root/hosts; cat /root/hosts >/etc/hosts; systemctl reload nginx; cat /root/quibbon.json >{Settings}; if [ -f /root/fleet.json ]; then cat /root/fleet.json >{Fleet}; quibbon restart; else quibbon leave-hub; fi");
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
