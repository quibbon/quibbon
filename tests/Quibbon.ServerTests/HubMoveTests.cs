using System.Text.Json.Nodes;
using DotNet.Testcontainers.Containers;
using static Quibbon.ServerTests.TestServer;

namespace Quibbon.ServerTests;

/// <summary>A hub for customers moves to another machine with its backup, and the servers follow without anything done on them.</summary>
[Order(6)]
public class HubMoveTests
{
    private const string Client = "0123456789abcdef0123456789abcdef";

    [Test]
    public async Task A_hub_moves_to_another_machine_and_its_servers_follow()
    {
        await using var first = await StartEmptyAsync();
        await using var second = await StartEmptyAsync();
        await using var web = await StartEmptyAsync();
        await Task.WhenAll(new[] { first, second, web }.Select(m => OnAsync(m, "sh /root/quibbon/install.sh --yes")));
        var (hubId, webId) = (await IdOfAsync(first), await IdOfAsync(web));
        Assert.That(await IdOfAsync(second), Is.Not.EqualTo(hubId));

        // A hub for customers, with one customer and its server.
        await CertifyAsync(first);
        await OnAsync(first, $$"""
            sed -i '0,/"harness": {/s||"hub": { "enabled": true, "acceptCalls": true, "forCustomers": true }, "clientAccess": { "url": "https://app.hub.test:8443", "certificate": "/etc/ssl/hub.crt", "key": "/etc/ssl/hub.key" }, "harness": {|' /etc/quibbon/quibbon.json
            systemctl stop quibbon
            echo '[{"id":"{{Client}}","name":"Miller Bikes"}]' >/var/lib/quibbon/clients.json
            echo '[{"Name":"web","Peer":"{{webId}}","HasConnected":false,"Client":"{{Client}}","Label":"web"}]' >/var/lib/quibbon/servers.json
            chown quibbon:quibbon /var/lib/quibbon/clients.json /var/lib/quibbon/servers.json
            quibbon restart
            """);
        await OnAsync(web, $"echo '{first.IpAddress} hub.test' >>/etc/hosts && quibbon join-hub hub.test:5089/{hubId}");
        await UntilAsync(async () => await IsThereAsync(first), async () => (await CardAsync(first))?.ToJsonString() ?? "It is not there.");
        var card = (await CardAsync(first))!;
        Assert.That(((bool)card["isClosed"]!, (string)card["client"]!["name"]!, card["cpu"]), Is.EqualTo((true, "Miller Bikes", (JsonNode?)null)));
        Assert.That(await AskAsync(first, "/api/servers/web/state"), Does.Contain("has not allowed you"));

        // The hub goes on after the backup.
        await OnAsync(first, "quibbon backup /root/hub.backup && systemctl is-active quibbon");
        Assert.That(await OnAsync(first, "stat -c '%U %a' /root/hub.backup; ls -d /var/lib/.quibbon-* 2>/dev/null || echo clean"), Is.EqualTo("root 600\nclean"));
        Assert.That(await OnAsync(first, "quibbon backup /root/hub.backup 2>&1 || echo refused"), Does.Contain("already a file").And.EndsWith("refused"));
        Assert.That(await OnAsync(first, "quibbon backup - | tar -tz | grep -c -e identity.pem -e quibbon.json"), Is.EqualTo("2"));
        await UntilAsync(() => IsThereAsync(first));
        var backup = await first.ReadFileAsync("/root/hub.backup");
        await second.CopyAsync(backup, "/root/hub.backup");

        // Whatever does not work leaves the other machine as it was: something else, a part, a newer version, settings that are wrong, and data with which it does not start.
        var own = await IdOfAsync(second);
        await OnAsync(second, """
            cd /root && head -c 2000 hub.backup >part && echo nothing >other
            mkdir new && tar -xzf hub.backup -C new && echo 99.0.0 >new/quibbon-version && tar -czf newer -C new quibbon-version etc var
            /opt/quibbon/quibbon --version >new/quibbon-version
            cp new/var/lib/quibbon/servers.json kept && echo x >new/var/lib/quibbon/servers.json && tar -czf data -C new quibbon-version etc var && cp kept new/var/lib/quibbon/servers.json
            sed -i 's/"acceptCalls": true/"acceptCalls": false/' new/etc/quibbon/quibbon.json && tar -czf settings -C new quibbon-version etc var
            """);
        foreach (var (file, reason) in new[] { ("part", "no whole backup"), ("other", "no whole backup"), ("newer", "99.0.0"), ("settings", "hub.forCustomers"), ("data", "did not start") })
        {
            Assert.That(await OnAsync(second, $"quibbon restore /root/{file} 2>&1 || echo refused"), Does.Contain(reason).And.EndsWith("refused"), file);
            Assert.That(await OnAsync(second, "systemctl is-active quibbon; ls -d /var/lib/quibbon-before-restore /var/lib/.quibbon-* 2>/dev/null || echo clean"), Is.EqualTo("active\nclean"), file);
            Assert.That(await IdOfAsync(second), Is.EqualTo(own), file);
        }

        // Now it has what the settings name. The first one is switched off, and the name leads to the second.
        await CertifyAsync(second);
        await OnAsync(first, "systemctl disable --now quibbon");
        var said = await OnAsync(second, "quibbon restore /root/hub.backup");
        Assert.That(said, Does.Contain("runs with the files of the backup"));
        Assert.That(await IdOfAsync(second), Is.EqualTo(hubId));
        await OnAsync(web, $"sed 's/^{first.IpAddress} /{second.IpAddress} /' /etc/hosts >/tmp/hosts && cat /tmp/hosts >/etc/hosts");
        await UntilAsync(() => IsThereAsync(second), async () => (await CardAsync(second))?.ToJsonString() ?? "It is not there.");
        Assert.That((string)(await CardAsync(second))!["client"]!["name"]!, Is.EqualTo("Miller Bikes"));
        Assert.That(await AskAsync(second, "/api/servers/web/state"), Does.Contain("has not allowed you"));

        // Only root and the service read it, and what was there before is kept for root.
        Assert.That(await OnAsync(second, "stat -c '%U %G %a' /etc/quibbon/quibbon.json /etc/quibbon/quibbon.env /var/lib/quibbon /var/lib/quibbon/identity.pem /var/lib/quibbon-before-restore"),
            Is.EqualTo("root quibbon 640\nroot root 600\nquibbon quibbon 700\nquibbon quibbon 600\nroot root 700"));
        Assert.That(await OnAsync(second, "quibbon restore /root/hub.backup 2>&1 || echo refused"), Does.Contain("earlier restore").And.EndsWith("refused"));
    }

    private static Task CertifyAsync(IContainer machine) => OnAsync(machine, """
        openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj /CN=app.hub.test -addext subjectAltName=DNS:app.hub.test -keyout /etc/ssl/hub.key -out /etc/ssl/hub.crt 2>/dev/null
        chown root:quibbon /etc/ssl/hub.key && chmod 0640 /etc/ssl/hub.key
        """);

    private static Task<string> IdOfAsync(IContainer machine) => OnAsync(machine, "quibbon id | grep -oE '[0-9a-f]{64}' | head -n 1");

    private static Task<string> AskAsync(IContainer machine, string path) => OnAsync(machine, $$"""
        rm -f /tmp/jar
        curl -s -c /tmp/jar -H 'Content-Type: application/json' -d "{\"token\":\"$(cat /var/lib/quibbon/dashboard-token)\"}" http://127.0.0.1:5088/api/login
        curl -s -b /tmp/jar http://127.0.0.1:5088{{path}}
        """);

    private static async Task<JsonNode?> CardAsync(IContainer hub) =>
        await AskAsync(hub, "/api/servers") is { } text && text.StartsWith('{') ? JsonNode.Parse(text)!["servers"]!.AsArray().FirstOrDefault(s => (string)s!["name"]! == "web") : null;

    private static async Task<bool> IsThereAsync(IContainer hub) => (bool?)(await CardAsync(hub))?["online"] == true;
}
