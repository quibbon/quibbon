using static Quibbon.ServerTests.TestServer;

namespace Quibbon.ServerTests;

/// <summary>Somebody gets in, and is kept out again, with a real SSH server, firewall and Docker.</summary>
[Order(1)]
public class SecurityTests
{
    private const string Ssh = "ssh -i /root/intruder -o BatchMode=yes -o StrictHostKeyChecking=no -o ConnectTimeout=5 intruder@127.0.0.1";

    /// <summary>From a container, which is another machine for the server.</summary>
    private static Task<string> ReachesAsync(int port) => ShellAsync($"docker exec shop-db nc -z -w 3 $(ip -4 route get 1.1.1.1 | sed -n 's/.* src \\([0-9.]*\\).*/\\1/p') {port} && echo yes || echo no");

    private static async Task<string> SignsInAsync() => await ShellAsync($"{Ssh} true 2>/dev/null && echo yes || echo no");

    private static async Task<string> ActAsync(string question)
    {
        var incident = await AskAsync(question);
        var proposal = incident["proposals"]!.AsArray().SingleOrDefault();
        Assert.That((string?)proposal?["state"], Is.EqualTo("succeeded"), incident.ToJsonString());
        return (string)proposal!["result"]!;
    }

    private static Task UndoAsync() => ShellAsync("python3 /root/drive.py undo");

    private static async Task<IEnumerable<string>> FindingsAsync() => (await StateAsync())["now"]!["watches"]!.AsArray().Single(w => (string)w!["id"]! == "security")!["findings"]!.AsArray().Select(f => (string)f!["title"]!);

    [Test, Order(1)]
    public async Task A_new_administrator_is_reported_and_kept_out()
    {
        Assert.That(await FindingsAsync(), Is.Empty);
        await ShellAsync("""
            useradd -m -s /bin/bash -G sudo intruder && ssh-keygen -q -t ed25519 -N '' -C 'who knows' -f /root/intruder
            install -d -o intruder -g intruder -m 700 /home/intruder/.ssh && install -o intruder -g intruder -m 600 /root/intruder.pub /home/intruder/.ssh/authorized_keys
            """);
        Assert.That(await SignsInAsync(), Is.EqualTo("yes"));
        const string Title = "There is a new account intruder";
        await UntilAsync(async () => (await StateAsync())["incidents"]!.AsArray().Any(i => (string)i!["title"]! == Title && (string)i["state"]! == "waitingForApproval"));

        var key = await ShellAsync("ssh-keygen -lf /root/intruder.pub | cut -d' ' -f2");
        await ActAsync($"RUN disable_ssh_key {{\"account\":\"intruder\",\"key\":\"{key}\"}}");
        Assert.That(await SignsInAsync(), Is.EqualTo("no"));
        Assert.That(await ShellAsync("stat -c '%U %a' /home/intruder/.ssh/authorized_keys"), Is.EqualTo("intruder 600"));
        await UndoAsync();
        Assert.That(await ShellAsync("grep change_undone /var/lib/quibbon-helper/audit.jsonl"), Does.Contain("\"by\":\"dashboard\""));
        Assert.That(await SignsInAsync(), Is.EqualTo("yes"));

        await ActAsync("RUN lock_account {\"account\":\"intruder\"}");
        Assert.That(await SignsInAsync(), Is.EqualTo("no"));
        await UndoAsync();
        Assert.That((await SignsInAsync(), await ShellAsync("getent shadow intruder | cut -d: -f8")), Is.EqualTo(("yes", "")));

        await ShellAsync($"systemd-run --quiet --collect {Ssh} sleep 900; sleep 3");
        var session = await ShellAsync("loginctl list-sessions --no-legend | grep intruder | awk '{print $1}' | head -1");
        await ActAsync($"RUN end_session {{\"session\":\"{session}\"}}");
        await ShellAsync("! pgrep -u intruder sleep");

        await ShellAsync($"python3 /root/drive.py approve '{Title}'");
        await UntilAsync(async () => !(await FindingsAsync()).Any());
        Assert.That(await ShellAsync("cat /root/alerts"), Does.Contain(Title));
    }

    [Test]
    public async Task An_ordinary_account_cannot_make_up_logins()
    {
        await ShellAsync("su shop -c 'for i in $(seq 1 25); do logger -t sshd \"Failed password for root from 198.51.100.77 port 4000$i ssh2\"; done'");
        await ShellAsync("ssh -o BatchMode=yes -o StrictHostKeyChecking=no nobodyhere@127.0.0.1 true 2>/dev/null; journalctl --sync");
        var seen = (await AskAsync("CHECK failed_logins {}")).ToJsonString();
        Assert.That(seen, Does.Contain("127.0.0.1").And.Not.Contains("198.51.100.77"));
    }

    [Test]
    public async Task The_administrator_cannot_be_locked_out()
    {
        var key = await ShellAsync("ssh-keygen -lf /root/.ssh/id_ed25519.pub | cut -d' ' -f2");
        await ShellAsync("chage -E 1 intruder 2>/dev/null || true");
        foreach (var action in new[] { $"disable_ssh_key {{\"account\":\"root\",\"key\":\"{key}\"}}", "lock_account {\"account\":\"root\"}", "close_port {\"port\":\"22\"}" })
            Assert.That((await AskAsync($"RUN {action}"))["proposals"]!.AsArray(), Is.Empty, action);
        await ShellAsync("chage -E -1 intruder 2>/dev/null || true");
    }

    [Test]
    public async Task A_port_of_a_program_or_a_container_is_closed_for_others_only()
    {
        await ShellAsync("systemd-run --quiet --unit=open python3 -m http.server 8070; docker run --quiet --detach --name open-cache -p 8090:6379 redis:8-alpine; sleep 3");
        await UntilAsync(async () => (await FindingsAsync()).Count(t => t.StartsWith("Port 80", StringComparison.Ordinal)) == 2);
        foreach (var port in new[] { 8070, 8090 })
        {
            Assert.That(await ReachesAsync(port), Is.EqualTo("yes"), $"{port}");
            await ActAsync($"RUN close_port {{\"port\":\"{port}\"}}");
            Assert.That(await ReachesAsync(port), Is.EqualTo("no"), $"{port}");
        }

        await ShellAsync("curl -s -o /dev/null http://127.0.0.1:8070/");
        await UntilAsync(async () => !(await FindingsAsync()).Any(t => t.StartsWith("Port 80", StringComparison.Ordinal)));
        // As after a reboot, when the rules are gone.
        await ShellAsync("iptables -F DOCKER-USER; quibbon restart; sleep 5");
        Assert.That(await ReachesAsync(8090), Is.EqualTo("no"));
        await UndoAsync();
        Assert.That((await ReachesAsync(8070), await ReachesAsync(8090)), Is.EqualTo(("yes", "yes")));
        await ShellAsync("systemctl stop open; docker rm --force open-cache");
    }

    [Test]
    public async Task The_hardening_test_finds_what_is_weak_until_it_is_repaired_or_intended()
    {
        async Task<List<string>> WeakAsync()
        {
            await ShellAsync("python3 /root/drive.py harden");
            var report = (await StateAsync())["now"]!["watches"]!.AsArray().Single(w => (string)w!["id"]! == "hardening")!["hardening"]!;
            Assert.That(report["notChecked"]!.AsArray(), Is.Empty);
            return [.. report["items"]!.AsArray().Where(i => !(bool)i!["isAccepted"]!).Select(i => (string)i!["name"]!)];
        }

        await ShellAsync("chmod 644 /etc/shadow; docker run --quiet --detach --name boss -p 6379:6379 -v /var/run/docker.sock:/var/run/docker.sock redis:8-alpine");
        await UntilAsync(async () => (await WeakAsync()) is var weak && weak.Contains("files-readable") && weak.Contains("container-boss") && weak.Contains("port-6379"));

        await ShellAsync("chmod 640 /etc/shadow");
        const string Title = "The container boss has rights over the whole server";
        await UntilAsync(async () => (await StateAsync())["incidents"]!.AsArray().Any(i => (string)i!["title"]! == Title && (string)i["state"]! == "waitingForApproval" && (string?)i["identifiedBy"] == "rules"));
        await ShellAsync($"python3 /root/drive.py approve '{Title}'");
        await UntilAsync(async () => (await WeakAsync()) is var weak && !weak.Contains("files-readable") && !weak.Contains("container-boss") && weak.Contains("port-6379"));
        await UndoAsync();
        await UntilAsync(async () => (await WeakAsync()).Contains("container-boss"));
        await ShellAsync("docker rm --force boss");
        await UntilAsync(async () => !(await WeakAsync()).Contains("container-boss"));
    }

    [Test]
    public async Task An_isolated_container_goes_on_alone_and_comes_back()
    {
        await ShellAsync("docker network create inner; docker run --quiet --detach --name odd --network inner --network-alias cache -p 8091:6379 redis:8-alpine; docker run --quiet --detach --name asks --network inner redis:8-alpine; sleep 2");
        const string Ask = "docker exec asks timeout 5 redis-cli -h cache ping 2>&1 | grep -q PONG && echo yes || echo no";
        Assert.That((await ShellAsync(Ask), await ReachesAsync(8091)), Is.EqualTo(("yes", "yes")));
        await ActAsync("RUN isolate_container {\"container\":\"odd\"}");
        Assert.That((await ShellAsync(Ask), await ReachesAsync(8091), await ShellAsync("docker inspect -f '{{.State.Running}}' odd")), Is.EqualTo(("no", "no", "true")));
        await UndoAsync();
        Assert.That((await ShellAsync(Ask), await ReachesAsync(8091)), Is.EqualTo(("yes", "yes")));
        await ShellAsync("docker rm --force odd asks; docker network rm inner");
    }
}
