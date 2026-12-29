using static Quibbon.ServerTests.TestServer;

namespace Quibbon.ServerTests;

/// <summary>The address for clients on a real server. It takes the port of the web server for a while, so it comes after the tests that need that one.</summary>
[Order(3)]
public class ClientPortTests
{
    [Test]
    public async Task Clients_come_in_at_the_port_of_websites_and_the_service_gets_no_right_for_it()
    {
        // In a container, every account may open every port. On a server it is like this.
        await ShellAsync("sysctl -qw net.ipv4.ip_unprivileged_port_start=1024");
        await ShellAsync("""
            openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj /CN=care.shop.test -addext subjectAltName=DNS:care.shop.test -keyout /etc/quibbon/clients.key -out /etc/quibbon/clients.crt 2>/dev/null
            chown root:quibbon /etc/quibbon/clients.key /etc/quibbon/clients.crt && chmod 0640 /etc/quibbon/clients.key /etc/quibbon/clients.crt
            cp -p /etc/quibbon/quibbon.json /root/before.json
            sed -i '0,/"telegram":/s||"clientAccess": { "url": "https://care.shop.test", "certificate": "/etc/quibbon/clients.crt", "key": "/etc/quibbon/clients.key" },\n  &|' /etc/quibbon/quibbon.json
            grep -q '"clientAccess"' /etc/quibbon/quibbon.json
            """);
        const string Files = "ls /etc/systemd/system/quibbon-clients.socket /etc/systemd/system/quibbon.service.d 2>/dev/null || true";
        const string Listens = "ss -Hltnp 'sport = :PORT' | grep -o '\"[a-z]*\"' | sort -u | tr '\\n' ' '";
        string At(int port) => Listens.Replace("PORT", $"{port}", StringComparison.Ordinal);
        string Get(string host, int port) => $"curl -s --max-time 10 --cacert /etc/quibbon/clients.crt --resolve {host}:{port}:127.0.0.1 -o /dev/null -w '%{{http_code}}' https://{host}:{port}/ || true";

        // A web server has the port.
        Assert.That(await ShellAsync("quibbon restart 2>&1 || echo refused"), Does.Contain("Port 443, which clientAccess.url needs, is already used on this server by nginx.").And.EndsWith("refused"));
        Assert.That((await ShellAsync(Files), await ShellAsync("systemctl is-active quibbon")), Is.EqualTo(("", "active")));

        await ShellAsync("systemctl stop nginx");
        // As an update does it. The check at its end finds things, because the web server is gone.
        Assert.That(await ShellAsync("sh /root/quibbon/install.sh --yes 2>&1 || [ $? -eq 3 ]"), Does.Contain("ok    The address for clients answers on this server."));
        foreach (var restart in new[] { "true", "systemctl restart quibbon", "quibbon restart", "systemctl kill --signal=KILL --kill-whom=main quibbon; sleep 8" })
        {
            await ShellAsync(restart);
            Assert.That(await ShellAsync(At(443)), Is.EqualTo("\"quibbon\" \"systemd\""), restart);
            Assert.That((await ShellAsync(Get("care.shop.test", 443)), await ShellAsync(Get("shop.test", 443))), Is.EqualTo(("200", "000")), restart);
        }

        // A browser leaves this port out, in the address and in the origin.
        Assert.That(await ShellAsync("curl -s --cacert /etc/quibbon/clients.crt --resolve care.shop.test:443:127.0.0.1 -X POST -H 'Content-Type: application/json' -H 'Origin: https://care.shop.test' -d '{}' -w '%{http_code}' https://care.shop.test/api/client/ask"), Does.Contain("challenge").And.EndsWith("200"));
        Assert.That(await ShellAsync("pid=$(systemctl show -p MainPID --value quibbon); stat -c %U /proc/$pid; grep -h '^Cap\\|^NoNewPrivs' /proc/$pid/status | awk '{print $2}' | sort -u; grep -c '^flags:.*02......$' /proc/$pid/fdinfo/3"),
            Is.EqualTo("quibbon\n0000000000000000\n1\n1"), "no rights, and what it starts does not get the socket");
        await ShellAsync("systemctl stop quibbon");
        Assert.That((await ShellAsync(At(443)), await ShellAsync(Get("care.shop.test", 443)), await ShellAsync("systemctl is-active quibbon || true")), Is.EqualTo(("", "000", "inactive")), "a caller does not start it again");
        await ShellAsync("systemctl start quibbon");

        // Another port, which this server has never seen open.
        await ShellAsync("sed -i 's|https://care.shop.test\"|https://care.shop.test:843\"|' /etc/quibbon/quibbon.json && quibbon restart && systemctl start nginx");
        // It looks at the certificate of the website when it starts, and then not for hours.
        await ShellAsync("quibbon restart");
        await KnownAsync();
        Assert.That((await ShellAsync(At(443)), await ShellAsync(At(843)), await ShellAsync(Get("care.shop.test", 843))), Is.EqualTo(("\"nginx\"", "\"quibbon\" \"systemd\"", "200")));
        Assert.That((await StateAsync())["now"]!["watches"]!.AsArray().Single(w => (string)w!["id"]! == "security")!.ToJsonString(), Does.Not.Contain("Port 843"));

        await ShellAsync("cat /root/before.json >/etc/quibbon/quibbon.json && quibbon restart");
        Assert.That((await ShellAsync(Files), await ShellAsync(At(843)), await ShellAsync("systemctl show -p TriggeredBy --value quibbon")), Is.EqualTo(("", "", "")));
        Assert.That(await ShellAsync(At(443)), Is.EqualTo("\"nginx\""));
        await KnownAsync();
    }
}
