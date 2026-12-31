using System.Text.Json.Nodes;
using static Quibbon.ServerTests.TestServer;

namespace Quibbon.ServerTests;

/// <summary>The address for clients on a real server. It takes the port of the web server for a while, so it comes after the tests that need that one.</summary>
[Order(3)]
public class ClientPortTests
{
    [Test, Order(1)]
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
        Assert.That(await ShellAsync("quibbon restart 2>&1 || echo refused"), Does.Contain("Port 443, which clientAccess.url needs, is already used on this server by nginx.").And.Contain("behindPort").And.EndsWith("refused"));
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

    /// <summary>A second server, which is only a service and a Quibbon of its own here. Its service is down, and somebody of the client who owns it lets it be started.</summary>
    [Test, Order(3)]
    public async Task Somebody_of_a_client_approves_with_a_passkey_and_the_service_runs_again()
    {
        const string Decide = "python3 /root/passkey.py care.shop.test:843 127.0.0.1 bikes approve", Audit = "cat /var/lib/quibbon/audit*.jsonl";
        async Task<JsonNode?> ProblemAsync() => JsonNode.Parse(await ShellAsync("python3 /root/drive.py problems bikes"))!.AsArray().FirstOrDefault(i => ((string)i!["title"]!).Contains("bikes-shop", StringComparison.Ordinal));
        async Task IsAsync(string state) => await UntilAsync(async () => (string?)(await ProblemAsync())?["state"] == state, async () => $"{await ShellAsync("python3 /root/drive.py problems bikes")}\n{await ShellAsync("journalctl -u bikes-care -n 40 --no-pager -o cat")}");

        await ShellAsync("""
            cp -p /etc/quibbon/quibbon.json /root/before.json; rm -f /root/alerts
            sed -i '0,/"telegram":/s||"clientAccess": { "url": "https://care.shop.test:843", "certificate": "/etc/quibbon/clients.crt", "key": "/etc/quibbon/clients.key" },\n  &|' /etc/quibbon/quibbon.json
            quibbon restart
            printf '[Service]\nExecStart=/bin/sleep infinity\n[Install]\nWantedBy=multi-user.target\n' >/etc/systemd/system/bikes-shop.service
            systemctl daemon-reload && systemctl enable --quiet --now bikes-shop
            mkdir -p /root/bikes/data /root/bikes/helper
            cat >/root/bikes/quibbon.json <<'EOF'
            { "dashboard": { "url": "http://127.0.0.1:5188" }, "port": 5189, "dataPath": "/root/bikes/data", "helperDataPath": "/root/bikes/helper",
              "monitor": { "intervalSeconds": 5, "services": ["bikes-shop"], "hardening": { "enabled": false } }, "harness": { "dryRun": false }, "llm": { "provider": "openai", "baseUrl": "http://127.0.0.1:9999/v1", "model": "stand-in" } }
            EOF
            """);
        try
        {
            await KnownAsync();
            await ShellAsync("/opt/quibbon/quibbon /root/bikes/quibbon.json --join-hub=$(quibbon id | grep -oE '[0-9a-f]{64}' | head -n 1) --manage");
            var id = await ShellAsync("/opt/quibbon/quibbon /root/bikes/quibbon.json --id | grep -oE '[0-9a-f]{64}' | head -n 1");
            await ShellAsync("systemd-run --quiet --unit=bikes-care /opt/quibbon/quibbon /root/bikes/quibbon.json");
            var code = await ShellAsync("python3 /root/drive.py invite 'Miller Bikes' mia");
            await ShellAsync($"python3 /root/drive.py give bikes 127.0.0.1:5189/{id} 'Miller Bikes'");
            await ShellAsync($"python3 /root/passkey.py care.shop.test:843 127.0.0.1 {code}");
            await UntilAsync(async () => await ShellAsync("python3 /root/drive.py problems bikes >/dev/null 2>&1 && echo yes || echo no") == "yes");

            await ShellAsync("systemctl stop bikes-shop");
            await UntilAsync(async () => (string?)(await ProblemAsync())?["state"] is not (null or "queued" or "investigating"));
            var title = (string)(await ProblemAsync())!["title"]!;
            await ShellAsync($"python3 /root/drive.py say bikes '{title}' 'RUN start_service {{\"service\":\"bikes-shop\"}}'");
            await IsAsync("waitingForApproval");

            Assert.That(await ShellAsync($"{Decide} 2>&1 || true"), Does.Contain("/confirm: 403").And.Contain("Your account may not decide on fixes"));
            Assert.That(await ShellAsync("systemctl is-active bikes-shop || true"), Is.EqualTo("inactive"));
            await ShellAsync("python3 /root/drive.py right mia yes");
            var decided = JsonNode.Parse(await ShellAsync(Decide))!;
            Assert.That((string)decided["shown"]!["effect"]!, Is.Not.Empty);
            Assert.That((bool)decided["answer"]!["succeeded"]!, Is.True, decided.ToJsonString());
            Assert.That(await ShellAsync("systemctl is-active bikes-shop"), Is.EqualTo("active"));

            Assert.That(await ShellAsync($"{Audit} | grep client_deci"), Does.Contain("client_decided").And.Contain("client_decision_ended").And.Contain("start_service").And.Contain("\"mia\"").And.Contain("Miller Bikes"));
            Assert.That(await ShellAsync("cat /root/bikes/helper/audit*.jsonl /root/bikes/data/audit*.jsonl 2>/dev/null || true"), Does.Contain("the hub (mia)"));
            await UntilAsync(async () => (await ShellAsync("cat /root/alerts 2>/dev/null || true")).Contains("mia of the client Miller Bikes approved this on bikes", StringComparison.Ordinal), async () => await ShellAsync("cat /root/alerts || true"));
            // Nothing waits any more, and the rules see that it runs.
            await UntilAsync(async () => (string?)(await ProblemAsync())?["state"] is null or "resolved");
            await ShellAsync($"! {Decide}");
        }
        finally
        {
            await ShellAsync("""
                python3 /root/drive.py take bikes || true; python3 /root/drive.py uninvite 'Miller Bikes' mia || true
                systemctl stop bikes-care; systemctl disable --quiet --now bikes-shop; rm -rf /etc/systemd/system/bikes-shop.service /root/bikes /root/passkey.json; systemctl daemon-reload
                cat /root/before.json >/etc/quibbon/quibbon.json && quibbon restart
                """);
            await KnownAsync();
        }
    }

    /// <summary>With the set-up of docs/install.md. Two visitors come from addresses of their own.</summary>
    [Test, Order(2)]
    public async Task Clients_and_websites_share_the_port_behind_a_web_server_and_the_real_caller_is_known()
    {
        const string Audit = "cat /var/lib/quibbon/audit*.jsonl";
        string From(string visitor, string command) => $"ip netns exec {visitor} {command}";
        string Get(string host, string address) => $"curl -s --max-time 10 --cacert {(host == "shop.test" ? "/etc/letsencrypt/live/shop.test/cert.pem" : "/etc/quibbon/clients.crt")} --resolve {host}:443:{address} -w ' %{{http_code}}' https://{host}/ | tail -c 30";
        await ShellAsync("""
            cp -p /etc/quibbon/quibbon.json /root/before.json; cp -rp /etc/nginx /root/before-nginx
            sysctl -qw net.ipv6.conf.all.disable_ipv6=0 net.ipv6.conf.default.disable_ipv6=0
            for n in 1 2; do
                ip netns add visitor$n
                ip link add outside$n type veth peer name eth0 netns visitor$n
                ip address add 198.51.$n.1/24 dev outside$n; ip address add 2001:db8:$n::1/64 dev outside$n nodad; ip link set outside$n up
                ip -n visitor$n address add 198.51.$n.7/24 dev eth0; ip -n visitor$n address add 2001:db8:$n::7/64 dev eth0 nodad; ip -n visitor$n link set eth0 up
            done
            """);
        try
        {
            await ShellAsync("""
                sed -i '0,/"telegram":/s||"clientAccess": { "url": "https://care.shop.test", "behindPort": 5444, "certificate": "/etc/quibbon/clients.crt", "key": "/etc/quibbon/clients.key" },\n  &|' /etc/quibbon/quibbon.json
                grep -q '"behindPort"' /etc/quibbon/quibbon.json
                quibbon restart
                """);
            await UntilAsync(async () => await ShellAsync("ss -Hltn 'sport = :5444'") != "");
            Assert.That(await ShellAsync("quibbon check 2>&1 || true"), Does.Contain("ok    Quibbon waits for clients at 127.0.0.1:5444, behind the web server.")
                .And.Contain("FAIL  The address for clients answers on this server: no.").And.Contain("on to 127.0.0.1:5444, with proxy_protocol on."), "nginx does not know it yet");

            // The website moves behind the stream, in one reload.
            await ShellAsync("""
                sed -i 's|    listen 443 ssl;|    listen 127.0.0.1:8443 ssl proxy_protocol;\n    set_real_ip_from 127.0.0.1;\n    real_ip_header proxy_protocol;\n    port_in_redirect off;|' /etc/nginx/conf.d/shop.conf
                cat >>/etc/nginx/nginx.conf <<'EOF'
                stream {
                    map $ssl_preread_server_name $behind {
                        care.shop.test  127.0.0.1:5444;
                        default         127.0.0.1:8443;
                    }
                    server {
                        listen 443;
                        listen [::]:443;
                        ssl_preread on;
                        preread_timeout 10s;
                        proxy_protocol on;
                        proxy_pass $behind;
                    }
                }
                EOF
                nginx -t 2>&1 && systemctl reload nginx && sleep 2
                """);
            Assert.That(await ShellAsync("quibbon check 2>&1 || true"), Does.Contain("ok    Quibbon waits for clients at 127.0.0.1:5444").And.Contain("ok    The address for clients answers on this server."));
            Assert.That(await ShellAsync("ss -Hltnp 'sport = :443' | grep -o '\"[a-z]*\"' | sort -u"), Is.EqualTo("\"nginx\""));
            Assert.That(await ShellAsync("ss -Hltn 'sport = :5444' | awk '{print $4}' | sort | tr '\\n' ' '"), Is.EqualTo("127.0.0.1:5444 [::1]:5444"));
            Assert.That(await ShellAsync("ls /etc/systemd/system/quibbon-clients.socket 2>/dev/null || true"), Is.Empty);

            foreach (var address in new[] { "198.51.1.1", "[2001:db8:1::1]" })
            {
                Assert.That(await ShellAsync(From("visitor1", Get("shop.test", address))), Is.EqualTo("welcome to the shop 200"), address);
                Assert.That(await ShellAsync(From("visitor1", Get("care.shop.test", address))), Does.EndWith("</html> 200").Or.EndWith(" 200").And.Not.Contain("shop"), address);
            }

            Assert.That(await ShellAsync("tail -n 20 /var/log/nginx/access.log"), Does.Contain("198.51.1.7 - ").And.Contain("2001:db8:1::7 - "), "the website knows its callers too");
            Assert.That(await ShellAsync(From("visitor1", "curl -s --max-time 5 telnet://198.51.1.1:5444 </dev/null; echo $?")), Is.EqualTo("7"), "nobody else reaches the port behind it");
            Assert.That(await ShellAsync(From("visitor1", "curl -s --max-time 5 telnet://198.51.1.1:8443 </dev/null; echo $?")), Is.EqualTo("7"));

            // Somebody creates a passkey with the link, over IPv4 and over IPv6.
            foreach (var (visitor, address, real) in new[] { ("visitor1", "198.51.1.1", "198.51.1.7"), ("visitor2", "2001:db8:2::1", "2001:db8:2::7") })
            {
                var code = await ShellAsync($"python3 /root/drive.py invite client-{visitor} {visitor}");
                Assert.That(await ShellAsync(From(visitor, $"python3 /root/passkey.py care.shop.test {address} {code}")), Does.Contain($"\"client\":\"client-{visitor}\"").Or.Contain($"\"client\": \"client-{visitor}\""));
                Assert.That(await ShellAsync($"{Audit} | grep '\"signed_in\"' | grep {visitor}"), Does.Contain($"\"{real}\"").And.Not.Contain("127.0.0.1"));
                // In the log of this client only, which nobody but the service reads.
                Assert.That(await ShellAsync($"for f in $(grep -l 'signed in with' /var/lib/quibbon/client-log/*.jsonl | xargs grep -l '\"{visitor}\"'); do stat -c '%U %a' $f; grep -c 'signed in with' $f; done"), Is.EqualTo("quibbon 600\n1"));
            }

            // One visitor uses up the attempts, and the other can still sign in.
            const string Ask = "curl -s --max-time 10 --cacert /etc/quibbon/clients.crt --resolve care.shop.test:443:198.51.N.1 -X POST -H 'Content-Type: application/json' -H 'Origin: https://care.shop.test' -d '{}' -o /dev/null -w '%{http_code} ' https://care.shop.test/api/client/ask";
            Assert.That(await ShellAsync(From("visitor1", $"sh -c \"for i in $(seq 1 70 | tr '\\n' ' '); do {Ask.Replace("198.51.N", "198.51.1", StringComparison.Ordinal)}; done\"")), Does.Contain("429"));
            Assert.That(await ShellAsync(From("visitor2", Ask.Replace("198.51.N", "198.51.2", StringComparison.Ordinal))), Is.EqualTo("200"));

            // Without Quibbon, the website goes on.
            await ShellAsync("systemctl stop quibbon");
            Assert.That(await ShellAsync(From("visitor1", Get("shop.test", "198.51.1.1"))), Is.EqualTo("welcome to the shop 200"));
            await ShellAsync("systemctl start quibbon");
            await UntilAsync(async () => await ShellAsync("curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:5088/ || true") == "200");
        }
        finally
        {
            await ShellAsync("""
                for n in 1 2; do python3 /root/drive.py uninvite client-visitor$n visitor$n || true; ip netns delete visitor$n; done
                rm -rf /etc/nginx && mv /root/before-nginx /etc/nginx && systemctl restart nginx
                cat /root/before.json >/etc/quibbon/quibbon.json && quibbon restart
                """);
            await KnownAsync();
        }
    }
}
