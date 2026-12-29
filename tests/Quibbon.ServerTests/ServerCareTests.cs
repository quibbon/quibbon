using System.Text.Json.Nodes;
using static Quibbon.ServerTests.TestServer;

namespace Quibbon.ServerTests;

/// <summary>What only a real server shows: the rights of the two processes, systemd, apt and Docker.</summary>
[Order(2)]
public class ServerCareTests
{
    private static async Task<JsonNode?> WatchAsync(string id) => (await StateAsync())["now"]!["watches"]!.AsArray().FirstOrDefault(w => (string)w!["id"]! == id);

    private static async Task<bool> IsWrongAsync(string id) => await WatchAsync(id) is { } watch && watch["findings"]!.AsArray().Count > 0;

    /// <returns>What the action answered.</returns>
    private static async Task<string> ActAsync(string question, bool succeeds = true)
    {
        var incident = await AskAsync(question);
        var proposals = incident["proposals"]!.AsArray();
        Assert.That(proposals, Has.Count.EqualTo(1), incident.ToJsonString());
        Assert.That((string)proposals[0]!["state"]!, Is.EqualTo(succeeds ? "succeeded" : "failed"), incident.ToJsonString());
        return (string)proposals[0]!["result"]!;
    }

    /// <returns>Why the harness refused.</returns>
    private static async Task<string> RefusedAsync(string question)
    {
        var incident = await AskAsync(question);
        Assert.That(incident["proposals"]!.AsArray(), Is.Empty);
        return incident["entries"]!.AsArray().Last(e => (string)e!["kind"]! is "rejected" or "note")!["text"]!.ToString();
    }

    [Test, Order(1)]
    public async Task The_installation_works_and_finds_what_runs_here()
    {
        Assert.That(await ShellAsync("quibbon check"), Does.Contain("Everything works.").And.Contain("Certificate of shop.test").And.Contain("shop-db: Connections in use")
            .And.Contain("shop-cache: Connections in use").And.Contain("Configuration of nginx: no mistakes").And.Contain("nginx connections:"));
        Assert.That(await ShellAsync("quibbon kits"), Does.Contain("ready: A kit of the administrator, your own"));
        Assert.That(await ShellAsync("stat -c '%U %G %a' /etc/quibbon/kits /etc/quibbon/kits/ready.json"), Is.EqualTo("root quibbon 750\nroot quibbon 640"));
    }

    [Test, Order(1)]
    public async Task A_phone_is_added_and_removed_by_the_administrator()
    {
        var shown = await ShellAsync("quibbon add-phone pixel");
        Assert.That(shown, Does.Contain("https://sre.shop.test:5443/#add/").And.Contain("█"));
        var code = shown.Split("#add/")[1][..32];
        const string Ask = "for wait in 1 2 3 4 5 6 7 8 9; do sleep 1; curl -sS --cacert /etc/quibbon/phone.crt -o /dev/null -w '%{http_code}' -H 'Origin: https://sre.shop.test:5443' -H 'Content-Type: application/json' -d '{\"value\":\"CODE\"}' https://sre.shop.test:5443/api/phone/invited 2>/dev/null && break; done";
        Assert.That(await ShellAsync(Ask.Replace("CODE", code, StringComparison.Ordinal)), Does.EndWith("200"));
        Assert.That(await ShellAsync("stat -c '%U %G %a' /etc/quibbon/quibbon.fleet.json; grep -c " + code + " /etc/quibbon/quibbon.fleet.json || true"), Is.EqualTo("root quibbon 640\n0"));
        await KnownAsync();
        await ShellAsync("python3 /root/drive.py account anna");
        Assert.That(await ShellAsync("stat -c '%U %G %a' /var/lib/quibbon/accounts.json"), Is.EqualTo("quibbon quibbon 600"));
        Assert.That(await ShellAsync("quibbon add-phone tablet --for anna"), Does.Contain("as anna, who is an operator"));
        Assert.That(await ShellAsync("grep -c '\"account\"' /etc/quibbon/quibbon.fleet.json; quibbon add-phone other --for nobody >/dev/null 2>&1 || echo refused"), Is.EqualTo("1\nrefused"));
        await ShellAsync("quibbon remove-device tablet");
        await ShellAsync("quibbon remove-device pixel");
        Assert.That(await ShellAsync(Ask.Replace("CODE", code, StringComparison.Ordinal)), Does.EndWith("404"));
        await KnownAsync();
    }

    [TestCase("backup:shop"), TestCase("reboot"), TestCase("failed"), TestCase("kit:flag:there"), TestCase("certificate:shop.test"), Order(2)]
    public async Task The_problems_of_the_server_are_found(string watch)
    {
        // The certificate has only four days left, but it was made for no more than that.
        Assert.That(await IsWrongAsync(watch), Is.EqualTo(watch != "certificate:shop.test"));
    }

    [Test, Order(3)]
    public async Task A_backup_runs_as_its_user_and_the_problem_is_over()
    {
        Assert.That(await ActAsync("RUN run_backup {\"backup\":\"shop\"}"), Does.Contain("users-"));
        Assert.That(await ShellAsync("stat -c %U /home/shop/backups/* | sort -u"), Is.EqualTo("shop"));
        await UntilAsync(async () => !await IsWrongAsync("backup:shop"));
    }

    [Test, Order(4)]
    public async Task An_own_kit_may_change_a_home_folder_and_a_failed_job_then_works()
    {
        await ActAsync("RUN restart_failed_unit {\"unit\":\"broken.service\"}", succeeds: false);
        Assert.That(await ActAsync("RUN ready_make {\"on\":\"flag\"}"), Does.Contain("Afterwards: flag: Flag: exit code 0"));
        Assert.That(await ActAsync("CHECK failed_unit {\"unit\":\"broken.service\"} RUN restart_failed_unit {\"unit\":\"broken.service\"}"), Does.Contain("is done"));
        await UntilAsync(async () => !await IsWrongAsync("failed") && !await IsWrongAsync("kit:flag:there"));
        Assert.That(await RefusedAsync("RUN restart_failed_unit {\"unit\":\"nginx.service\"}"), Does.Contain("not among the failed units"));
    }

    [Test]
    public async Task A_query_of_a_database_can_be_ended_only_while_it_runs()
    {
        await ShellAsync("docker exec -d shop-db psql -U shop -d postgres -c 'select pg_sleep(600)'; sleep 2");
        var pid = await ShellAsync("docker exec shop-db psql -XAtU shop -d postgres -c \"select pid from pg_stat_activity where query like 'select pg_sleep%'\"");
        var question = $"CHECK postgres_queries {{\"on\":\"shop-db\"}} RUN postgres_end_query {{\"on\":\"shop-db\",\"pid\":\"{pid}\"}}";

        Assert.That(await ActAsync(question), Does.StartWith("Done."));
        Assert.That(await RefusedAsync(question), Does.Contain($"does not show {pid} now"));
    }

    [Test]
    public async Task PM2_of_another_account_is_found_watched_and_its_apps_restart()
    {
        await UntilAsync(async () => await IsWrongAsync("kit:pm2-shop:running"), async () => $"{await WatchAsync("kit:pm2-shop:running")}\n{await ShellAsync("systemctl status pm2-shop --no-pager; su shop -c 'PATH=/home/shop/.nvm/node/bin:$PATH pm2 list --no-color'; tail -n 40 /home/shop/.pm2/pm2.log; grep -E 'name|status' /home/shop/.pm2/dump.pm2 || true")}");
        Assert.That((await WatchAsync("kit:pm2-shop:running"))!.ToJsonString(), Does.Contain("mailer was given up after").And.Not.Contain("web"));

        var restarted = await AskAsync("CHECK pm2_apps {\"on\":\"pm2-shop\"} RUN pm2_restart {\"on\":\"pm2-shop\",\"app\":\"web\"}");
        Assert.That((string)restarted["proposals"]![0]!["state"]!, Is.EqualTo("succeeded"), restarted.ToJsonString());
        Assert.That((string)restarted["proposals"]![0]!["result"]!, Does.Contain("web | online | 1 restarts"));
        Assert.That(restarted.ToJsonString(), Does.Not.Contain("secret-of-the-app"));
        Assert.That((await AskAsync("CHECK pm2_logs {\"on\":\"pm2-shop\",\"app\":\"mailer\"}")).ToJsonString(), Does.Contain("no mail server"));
        Assert.That(await RefusedAsync("RUN pm2_restart {\"on\":\"pm2-shop\",\"app\":\"all\"}"), Does.Contain("not allowed"));

        await ActAsync("RUN pm2_stop {\"on\":\"pm2-shop\",\"app\":\"mailer\"}");
        // Looking at it must not start another PM2, which would belong to Quibbon.
        await ShellAsync("systemctl stop pm2-shop");
        await UntilAsync(async () => (await WatchAsync("kit:pm2-shop:running"))!.ToJsonString().Contains("cannot be reached", StringComparison.Ordinal));
        await AskAsync("CHECK pm2_logs {\"on\":\"pm2-shop\",\"app\":\"web\"}");
        Assert.That(await ShellAsync("pgrep -f 'PM2 v.*[G]od' || true"), Is.Empty);
        await ShellAsync("systemctl start pm2-shop");
    }

    [Test]
    public async Task An_application_without_a_kit_is_proposed()
    {
        await ShellAsync("docker run --quiet --detach --name new-cache redis:8-alpine");
        Assert.That(await ShellAsync("quibbon kits; docker rm --force new-cache >/dev/null"), Does.EndWith("""{"kit":"redis","name":"new-cache","in":"docker:new-cache"}"""));
    }

    [Test, Order(5)]
    public async Task Requests_that_fail_and_a_configuration_with_mistakes_are_found()
    {
        Assert.That((await IsWrongAsync("web-errors:nginx-access"), await IsWrongAsync("configuration:nginx")), Is.EqualTo((false, false)));

        await ShellAsync("for i in $(seq 200); do curl -s -o /dev/null https://shop.test/broken?secret=$i; done");
        // Quibbon looks again after every action.
        await ActAsync("RUN run_command {\"command\":\"echo nonsense > /etc/nginx/conf.d/new.conf\"}");
        await UntilAsync(async () => await IsWrongAsync("web-errors:nginx-access") && await IsWrongAsync("configuration:nginx"));
        Assert.That((string)(await WatchAsync("web-errors:nginx-access"))!["findings"]![0]!["details"]!, Does.Contain("times 500 for /broken").And.Not.Contain("secret"));
        Assert.That(await RefusedAsync("RUN reload_service {\"service\":\"nginx\"}"), Does.Contain("has mistakes"));

        await ActAsync("RUN run_command {\"command\":\"rm /etc/nginx/conf.d/new.conf\"}");
        await UntilAsync(async () => !await IsWrongAsync("configuration:nginx"));
    }

    [Test]
    public async Task A_service_stopped_on_purpose_is_no_problem_and_starts_again()
    {
        await ActAsync("RUN reload_service {\"service\":\"nginx\"}");
        await ActAsync("RUN stop_service {\"service\":\"nginx\",\"hours\":\"1\"}");
        await UntilAsync(async () => (string)(await StateAsync())["now"]!["services"]!.AsArray().First(s => (string)s!["name"]! == "nginx")!["state"]! == "stoppedOnPurpose");
        Assert.That((await StateAsync())["incidents"]!.AsArray().Select(i => (string)i!["title"]!), Has.None.Contains("nginx is stopped"));
        await ActAsync("RUN start_service {\"service\":\"nginx\"}");
        Assert.That(await ShellAsync("systemctl is-active nginx"), Is.EqualTo("active"));
    }

    [Test]
    public async Task A_certificate_is_renewed_and_nginx_uses_it() =>
        Assert.That(await ActAsync("RUN renew_certificate {\"website\":\"shop.test\"}"), Does.StartWith("The certificate was renewed"));

    [Test]
    public async Task The_log_of_a_container_is_emptied_while_it_runs()
    {
        Assert.That(await RefusedAsync("RUN trim_container_log {\"container\":\"docker:shop-db\"}"), Does.Contain("nothing worth losing it"));
        await ShellAsync("head -c 11M /dev/zero >>$(docker inspect -f '{{.LogPath}}' shop-db)");
        await ActAsync("RUN trim_container_log {\"container\":\"docker:shop-db\"}");
        Assert.That(await ShellAsync("stat -c %s $(docker inspect -f '{{.LogPath}}' shop-db)"), Is.EqualTo("0"));
        Assert.That((await AskAsync("CHECK container_usage {}"))["entries"]!.ToJsonString(), Does.Contain("300.0 MB"));
    }

    [Test]
    public async Task A_runaway_process_is_ended()
    {
        var pid = await ShellAsync("yes >/dev/null 2>&1 & echo $!");
        await ActAsync($"CHECK processes {{}} RUN end_process {{\"pid\":\"{pid}\"}}");
        await ShellAsync($"! grep -qs yes /proc/{pid}/comm");
        Assert.That(await RefusedAsync($"CHECK processes {{}} RUN end_process {{\"pid\":\"{await ShellAsync("pidof dockerd")}\"}}"), Is.Not.Empty);
    }

    [Test]
    public async Task Any_command_runs_exactly_as_it_was_shown()
    {
        Assert.That(await ActAsync("RUN run_command {\"command\":\"echo $HOME $((1+2)) '$x' > /home/shop/x; cat /home/shop/x; id -un\"}"), Is.EqualTo("Done. /root 3 $x\nroot"));
        Assert.That(await ActAsync("RUN run_command {\"command\":\"exit 3\"}", succeeds: false), Does.Contain("exit code 3"));
    }

    [Test]
    public async Task The_terminal_is_one_of_the_account_and_ends_with_the_page()
    {
        const string SignIn = "'assword:>only-for-this-test'";
        Assert.That(await ShellAsync("python3 /root/terminal.py wrong"), Does.StartWith("403"));
        Assert.That(await ShellAsync("python3 /root/terminal.py 'assword:>something-else' 'nothing>exit'"), Does.Contain("Authentication failure").And.EndsWith("closed"));

        var seen = await ShellAsync($"python3 /root/terminal.py {SignIn} '$ >id -un; stty size; echo first-$((1+1))' 'first-2>size' '>stty size; echo second-$((1+1))' 'second-2>exit'");
        Assert.That(seen.ReplaceLineEndings("\n"), Does.Contain("shop\n33 101\n").And.Contain("44 120\n").And.EndsWith("closed"));

        Assert.That(await ShellAsync($"python3 /root/terminal.py {SignIn} '$ >sleep 4711'"), Does.EndWith("open"));
        await UntilAsync(async () => (await ShellAsync("pgrep -x -a sleep || true")).Contains("4711") == false);
        await ShellAsync("grep terminal-opened /var/lib/quibbon-helper/audit.jsonl | grep -q shop && ! grep -q only-for-this-test /var/lib/quibbon-helper/audit.jsonl");
    }

    [Test]
    public async Task A_reboot_is_an_appointment_that_anybody_can_cancel()
    {
        Assert.That(await ActAsync("RUN reboot_server {}"), Does.StartWith("The server reboots at"));
        await ShellAsync("test -f /run/systemd/shutdown/scheduled && shutdown -c");
    }

    [Test]
    public async Task What_changed_on_the_server_is_seen_by_the_AI_and_on_the_page()
    {
        async Task<string> ChangesAsync() => (string)(await AskAsync("CHECK recent_changes {}"))["entries"]!.AsArray().Last(e => ((string)e!["title"]!).StartsWith("recent_changes", StringComparison.Ordinal))!["text"]!;

        await ShellAsync("docker run -d --name extra -e SECRET=first-value redis:8-alpine && sleep 6");
        Assert.That(await ChangesAsync(), Does.Contain("Container extra was created, from the image redis:8-alpine"));

        await ShellAsync("""
            docker rm -f extra && docker run -d --name extra -e SECRET=other-value redis:8-alpine
            echo '# edited' >>/etc/nginx/conf.d/shop.conf
            systemctl restart nginx
            sleep 6
            """);
        Assert.That(await ChangesAsync(), Does.Contain("Container extra was created again, with other values in its environment (SECRET)")
            .And.Contain("Service nginx was started again").And.Not.Contain("-value").And.Not.Contain("only-for-this-test"));

        // The AI gets the beginning of a long list only, and the other tests edit many files.
        await ShellAsync("grep -rqs --include=timeline.json '/etc/nginx/conf.d/shop.conf was changed' /var/lib/quibbon /var/lib/quibbon-helper");

        await ActAsync("RUN restart_service {\"service\":\"docker:shop-cache\"}");
        await ShellAsync("docker rm -f extra && sleep 6");
        var text = await ChangesAsync();
        Assert.That(text, Does.Contain("Container extra was removed").And.Contain("Container shop-cache was started again").And.Match("Quibbon did: .*shop-cache.* \\(approved by"));

        var page = JsonNode.Parse(await ShellAsync("python3 /root/drive.py timeline"))!.AsArray();
        Assert.That(page.Select(e => (string)e!["kind"]!).Distinct(), Is.SupersetOf(new[] { "start", "container", "service", "settings", "action" }));
        // Nothing of it is a secret, but only the helper keeps it.
        Assert.That(await ShellAsync("stat -c '%U %a' /var/lib/quibbon-helper; ls /var/lib/quibbon-helper/timeline"), Does.StartWith("root 700").And.Contain("timeline-files.json"));
        Assert.That(await ShellAsync("journalctl -u quibbon-helper --no-pager -o cat | grep 'changes on this server' || true"), Is.Empty);
    }

    [Test, Order(90)]
    public async Task A_container_gets_a_newer_image_and_the_old_one_comes_back()
    {
        // A publisher on this server, so that there is something newer whenever the test wants it.
        await ShellAsync("""
            for wait in 5 15 30 0; do docker pull --quiet registry:2 && break; sleep $wait; done
            docker run --quiet --detach --name registry -p 127.0.0.1:5000:5000 registry:2 && sleep 3
            docker tag redis:8-alpine localhost:5000/cache:8 && docker push --quiet localhost:5000/cache:8 && docker pull --quiet localhost:5000/cache:8
            docker network create shop && docker network create other && docker rm --force --volumes shop-cache
            docker run --detach --name shop-cache --restart unless-stopped --network shop --network-alias cache -p 8092:6379 -v /data -e REDIS_PASSWORD=only-for-this-test -e MODE=mine --label com.docker.compose.image=sha256:0 localhost:5000/cache:8 redis-server --requirepass only-for-this-test
            docker network connect --alias second other shop-cache && docker run --quiet --detach --name asks --network shop redis:8-alpine && docker network connect other asks && sleep 2
            docker exec -e REDISCLI_AUTH=only-for-this-test shop-cache redis-cli set flower rose
            """);
        const string Update = "RUN update_container {\"container\":\"shop-cache\"}";
        const string Seen = """
            for name in cache second; do docker exec -e REDISCLI_AUTH=only-for-this-test asks timeout 5 redis-cli -h $name get flower; done
            docker exec shop-cache sh -c 'echo $MODE $NEW $REDIS_PASSWORD'
            docker inspect -f '{{.HostConfig.RestartPolicy.Name}} {{(index (index .HostConfig.PortBindings "6379/tcp") 0).HostPort}} {{.Config.Image}} {{len .Mounts}} {{eq .Image (index .Config.Labels "com.docker.compose.image")}}' shop-cache
            docker ps --all --format '{{.Names}}' | grep -c shop-cache
            """;
        const string Before = "rose\nrose\nmine only-for-this-test\nunless-stopped 8092 localhost:5000/cache:8 1 ";
        async Task PublishAsync(string change) => await ShellAsync($"docker tag localhost:5000/cache:8 kept && printf 'FROM redis:8-alpine\n{change}\n' | docker build --quiet -t localhost:5000/cache:8 - && docker push --quiet localhost:5000/cache:8 && docker tag kept localhost:5000/cache:8");
        Assert.That(await ShellAsync(Seen), Is.EqualTo(Before + "false\n1"));
        Assert.That(await RefusedAsync(Update), Does.Contain("already has the newest image"));

        await PublishAsync("ENV NEW=yes MODE=theirs\\nLABEL org.opencontainers.image.version=8.99");
        Assert.That(await ActAsync(Update), Does.Contain("version 8.99"));
        Assert.That(await ShellAsync(Seen), Is.EqualTo("rose\nrose\nmine yes only-for-this-test\nunless-stopped 8092 localhost:5000/cache:8 1 true\n1"));

        // The settings of the container have secrets, and those stay with the helper.
        Assert.That((await StateAsync())["changes"]!.ToJsonString(), Does.Contain("shop-cache").And.Not.Contain("only-for-this-test"));
        await ShellAsync("docker image prune --force; python3 /root/drive.py undo");
        Assert.That(await ShellAsync(Seen), Is.EqualTo(Before + "true\n1"));
        Assert.That((await StateAsync())["changes"]!.AsArray(), Is.Empty);
        Assert.That(await ShellAsync("docker images --quiet quibbon-before"), Is.Empty);
        Assert.That(await RefusedAsync(Update), Does.Contain("already has the newest image"), "nobody wants to hear again of the one that was undone");

        // One that does not run at all: the old container itself comes back.
        await PublishAsync("ENTRYPOINT [\"sh\", \"-c\", \"echo it is broken; exit 3\"]");
        var id = await ShellAsync("docker inspect -f '{{.Id}}' shop-cache");
        Assert.That(await ActAsync(Update, succeeds: false), Does.Contain("does not keep running").And.Contain("it is broken"));
        Assert.That(await ShellAsync("docker inspect -f '{{.Id}}' shop-cache"), Is.EqualTo(id));
        Assert.That(await ShellAsync(Seen), Is.EqualTo(Before + "true\n1"));
        Assert.That((await StateAsync())["changes"]!.AsArray(), Is.Empty);

        await ShellAsync("docker exec shop-cache sh -c 'echo orders > /srv/shop.db'");
        Assert.That(await RefusedAsync(Update), Does.Contain("/srv/shop.db"));
        await ShellAsync("docker rm --force --volumes asks registry");
    }

    [Test, Order(95)]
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
        Assert.That((await WatchAsync("security"))!.ToJsonString(), Does.Not.Contain("Port 843"));

        await ShellAsync("cat /root/before.json >/etc/quibbon/quibbon.json && quibbon restart");
        Assert.That((await ShellAsync(Files), await ShellAsync(At(843)), await ShellAsync("systemctl show -p TriggeredBy --value quibbon")), Is.EqualTo(("", "", "")));
        Assert.That(await ShellAsync(At(443)), Is.EqualTo("\"nginx\""));
        await KnownAsync();
    }

    [Test, Order(100)]
    public async Task Security_updates_are_installed()
    {
        Assert.That(string.Join(' ', (await WatchAsync("updates"))!["lines"]!.AsArray()), Does.Contain("waiting:"));
        var step = await ShellAsync("python3 /root/drive.py updates");
        Assert.That(step, Does.Contain("\"step\": \"watching\"").And.Contain("security updates are installed"));
        await UntilAsync(async () => string.Join(' ', (await WatchAsync("updates"))!["lines"]!.AsArray()).Contains("none waiting", StringComparison.Ordinal));
        // A minute later, needrestart restarts the services that use the updated packages, and Quibbon is one of them. It must come back.
        await UntilAsync(async () => await ShellAsync("systemctl list-units --all --no-legend 'run-*' | grep -c needrestart || true") == "0");
        await KnownAsync();
        await UntilAsync(async () => (await ShellAsync("python3 /root/drive.py timeline")).Contains("packages were updated", StringComparison.Ordinal));
    }
}
