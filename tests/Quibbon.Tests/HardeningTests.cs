using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Security;

namespace Quibbon.Tests;

public class HardeningTests
{
    private const string Safe = "port 22\npermitrootlogin without-password\npasswordauthentication no\nkbdinteractiveauthentication no\nusepam yes\npermitemptypasswords no\nciphers aes256-gcm@openssh.com\nkexalgorithms curve25519-sha256\nauthenticationmethods any\n";
    private const string Ufw = "-P INPUT DROP\n-A INPUT -j ufw-user-input\n-A ufw-user-input -p tcp -m tcp --dport 22 -j ACCEPT\n";

    private readonly FakeClock _clock = new();
    private readonly Settings _settings = new();
    private TempFolder _folder = null!;
    private AuditLog _audit = null!;
    private ServerChanges _changes = null!;
    private Hardening _hardening = null!;
    private string _ports = "", _ssh = "", _iptables = "", _nft = "", _stat = "", _found = "", _apt = "";
    private int _runs;
    private bool _sshFails;

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _folder.File("etc/passwd", "root:x:0:0:root:/root:/bin/bash\nalex:x:1000:1000::/home/alex:/bin/bash\n");
        _folder.File("etc/shadow", "root:*:20000:0:99999:7:::\nalex:$6$x:20000:0:99999:7:::\n");
        _folder.File("etc/group", "root:x:0:\nsudo:x:27:alex\n");
        _folder.File("usr/sbin/sshd", "");
        (_ports, _ssh, _iptables, _nft, _stat, _found, _apt) = (Listen("0.0.0.0", 22, "sshd"), Safe, Ufw, "", "", "", "");
        (_runs, _sshFails) = (0, false);
        _audit = new AuditLog(Path.Combine(_folder.Path, "audit"), _clock);
        var runner = new FakeRunner(Answer);
        _changes = new ServerChanges(runner, new FreeRunner(runner), new DockerClient(new HttpClient()), _audit, _clock, Path.Combine(_folder.Path, "changes.json"));
        _hardening = Open();
    }

    [TearDown]
    public void TearDown()
    {
        _hardening.Dispose();
        _changes.Dispose();
        _folder.Dispose();
    }

    private ProcessResult Answer(string file, IReadOnlyList<string> arguments)
    {
        if (file == "/usr/sbin/sshd" && arguments.Any(a => a.StartsWith("user=root,", StringComparison.Ordinal))) _runs++;
        return file switch
        {
            "/usr/sbin/sshd" => _sshFails ? new ProcessResult(255, "", "no hostkeys available") : new ProcessResult(0, _ssh, ""),
            "ss" => new ProcessResult(0, _ports, ""), "iptables" => new ProcessResult(0, _iptables, ""), "nft" => new ProcessResult(0, _nft, ""),
            "stat" => new ProcessResult(0, _stat, ""), "find" => new ProcessResult(0, _found, ""), "apt-config" => new ProcessResult(0, _apt, ""),
            _ => new ProcessResult(0, "", ""),
        };
    }

    private Hardening Open()
    {
        var (runner, docker) = (new FakeRunner(Answer), new DockerClient(new HttpClient()));
        return new Hardening(new HardeningChecks(runner, docker, new AccessReader(runner, docker, _clock, _folder.Path), _changes, _settings, _clock, _folder.Path), _settings.Monitor.Hardening, _changes, _clock, Path.Combine(_folder.Path, "hardening.json"));
    }

    private static string Listen(string address, int port, string program) => $"LISTEN 0 128 {address}:{port} 0.0.0.0:* users:((\"{program}\",pid=2,fd=3))\n";

    /// <summary>Containers are tested on their own below, because the Docker of this computer is none of ours.</summary>
    private async Task<List<string>> NamesAsync() => [.. (await _hardening.CheckAsync(default)).Items.Where(i => i.Area != "containers").Select(i => i.Name)];

    private async Task<HardeningItem> OnlyAsync(string name) => (await _hardening.CheckAsync(default)).Items.Single(i => i.Name == name);

    [Test]
    public async Task A_well_kept_server_has_no_findings()
    {
        Assert.That(await NamesAsync(), Is.Empty);
        Assert.That(_hardening.Current!.Checked, Is.SupersetOf(new[] { "SSH", "firewall", "open ports", "accounts", "file permissions", "updates" }));
    }

    [Test]
    public async Task A_password_over_ssh_is_worst_for_root_and_only_counts_where_it_is_enough()
    {
        _ssh = Safe.Replace("passwordauthentication no", "passwordauthentication yes", StringComparison.Ordinal);
        var item = await OnlyAsync("ssh-password");
        Assert.That((item.Level, item.State), Is.EqualTo((HardeningLevel.Important, "alex")));
        Assert.That(item.Steps[0].Text, Does.Contain("no key yet for alex"));

        _folder.File("etc/shadow", "root:$6$y:20000:0:99999:7:::\nalex:$6$x:20000:0:99999:7:::\n");
        Assert.That((await OnlyAsync("ssh-password")).State, Is.EqualTo("alex"), "root only comes in with a key");
        _ssh = _ssh.Replace("without-password", "yes", StringComparison.Ordinal);
        item = await OnlyAsync("ssh-password");
        Assert.That((item.Level, item.State), Is.EqualTo((HardeningLevel.Urgent, "alex,root")));

        var open = _ssh;
        _ssh = open.Replace("authenticationmethods any", "authenticationmethods publickey,password", StringComparison.Ordinal);
        Assert.That(await NamesAsync(), Is.Empty);
        _ssh = open + "allowusers al*@10.0.0.1\n";
        Assert.That((await OnlyAsync("ssh-password")).State, Is.EqualTo("alex"));
        _ssh = open;
        _ports = Listen("100.64.0.5", 22, "sshd");
        Assert.That(await NamesAsync(), Is.Empty, "only reachable over the VPN");
    }

    [Test]
    public async Task Passwords_that_pam_asks_for_count_too()
    {
        _ssh = Safe.Replace("kbdinteractiveauthentication no", "kbdinteractiveauthentication yes", StringComparison.Ordinal);
        Assert.That(await NamesAsync(), Is.EqualTo(new[] { "ssh-password" }));
    }

    [Test]
    public async Task Without_a_firewall_the_steps_keep_ssh_open_and_offer_no_database()
    {
        _iptables = "-P INPUT ACCEPT\n-P FORWARD DROP\n-A INPUT -s 203.0.113.9/32 -j DROP\n";
        _ports += Listen("*", 443, "nginx") + Listen("0.0.0.0", 6379, "redis-server") + Listen("127.0.0.1", 5432, "postgres");
        var report = await _hardening.CheckAsync(default);
        Assert.That(report.Items.Where(i => i.Area != "containers").Select(i => i.Name), Is.EqualTo(new[] { "port-6379", "firewall" }), "the worst first");
        Assert.That(report.Items.Single(i => i.Name == "firewall").Steps.Select(s => s.Command), Does.Contain("sudo ufw allow 22,443/tcp"));
    }

    [Test]
    public async Task A_port_behind_the_firewall_is_fine_until_a_rule_opens_it()
    {
        _ports += Listen("0.0.0.0", 5432, "postgres");
        Assert.That(await NamesAsync(), Is.Empty);
        _iptables = Ufw + "-A ufw-user-input -s 198.51.100.7/32 -p tcp -m tcp --dport 5432 -j ACCEPT\n";
        Assert.That(await NamesAsync(), Is.Empty, "for one address");
        _iptables = Ufw + "-A ufw-user-input -p tcp -m multiport --dports 80,5400:5500 -j ACCEPT\n";
        Assert.That(await NamesAsync(), Is.EqualTo(new[] { "port-5432" }));
    }

    [Test]
    public void The_rules_of_nft_are_understood_and_those_of_docker_are_no_firewall()
    {
        var wall = HardeningChecks.Wall.Read("""
            table inet filter {
              chain input {
                type filter hook input priority filter; policy drop;
                iif "lo" accept
                tcp dport { 22, 8000-8010 } counter packets 12 bytes 800 accept
                ip saddr 198.51.100.7 tcp dport 5432 accept
              }
            }
            """, "", "");
        Assert.That((wall.IsOn, wall.IsOnForIpv6, wall.CoversContainers), Is.EqualTo((true, true, false)));
        Assert.That((wall.Allows(22), wall.Allows(8005), wall.Allows(5432)), Is.EqualTo((true, true, false)));

        var docker = HardeningChecks.Wall.Read("table ip filter {\n chain FORWARD {\n type filter hook forward priority filter; policy drop;\n }\n chain INPUT {\n type filter hook input priority filter; policy accept;\n ip saddr 203.0.113.9 drop\n }\n}", "-P INPUT ACCEPT\n-P FORWARD DROP\n-A DOCKER-USER -s 203.0.113.9/32 -j DROP\n", "");
        Assert.That((docker.IsOn, docker.CoversContainers), Is.EqualTo((false, false)));
        // firewalld lets nearly everything through its chains, and refuses the rest at the end.
        Assert.That(HardeningChecks.Wall.Read("table inet firewalld {\n chain filter_INPUT {\n type filter hook input priority filter + 10; policy accept;\n ct state { established, related } accept\n jump filter_INPUT_ZONES\n reject with icmpx admin-prohibited\n }\n}", "", "").IsOn, Is.True);
        Assert.That(HardeningChecks.Wall.Read("", "-P INPUT DROP\n-A DOCKER-USER -i eth0 -j DROP\n", "") is { IsOn: true, IsOnForIpv6: false, CoversContainers: true }, Is.True);
    }

    [Test]
    public async Task Accounts_and_files_that_are_open_to_others_are_found()
    {
        _folder.File("etc/passwd", "root:x:0:0:root:/root:/bin/bash\nalex:x:1000:1000::/home/alex:/bin/bash\ntoor:x:0:0::/root:/bin/sh\ndaemon:x:1:1::/:/usr/sbin/nologin\n");
        _folder.File("etc/shadow", "root:$1$old:20000:0:99999:7:::\nalex::20000:0:99999:7:::\ntoor:*:20000:0:99999:7:::\ndaemon::20000:0:99999:7:::\n");
        _stat = $"644 root shadow {_folder.Path}/etc/shadow\n664 root root {_folder.Path}/etc/passwd\n664 root staff {_folder.Path}/etc/group\n";
        _found = $"{_folder.Path}/etc/cron.d/it's\n";
        var items = (await _hardening.CheckAsync(default)).Items.Where(i => i.Area != "containers").ToDictionary(i => i.Name, i => i.State);
        Assert.That(items, Is.EquivalentTo(new Dictionary<string, string>
        {
            ["account-empty-password"] = "alex", ["account-old-password"] = "root", ["account-second-root"] = "toor", ["files-readable"] = "/etc/shadow", ["files-writable"] = "/etc/cron.d/it's,/etc/group",
        }));
        Assert.That(File.ReadAllText(Path.Combine(_folder.Path, "hardening.json")), Does.Not.Contain("$1$old"));
    }

    [Test]
    public async Task An_old_system_is_urgent_and_updates_by_hand_are_a_tip()
    {
        _folder.File("etc/os-release", "PRETTY_NAME=\"Ubuntu 20.04.6 LTS\"\nID=ubuntu\nVERSION_CODENAME=focal\n");
        _folder.File("usr/share/distro-info/ubuntu.csv", $"version,codename,series,created,release,eol,eol-server,eol-esm\n20.04 LTS,Focal Fossa,focal,2019-10-17,2020-04-23,{_clock.Now.AddDays(-2):yyyy-MM-dd},{_clock.Now.AddDays(-2):yyyy-MM-dd},2099-04-23\n");
        _folder.File("usr/bin/apt-get", "");
        _folder.File("usr/bin/unattended-upgrade", "");
        _apt = "APT::Periodic::Update-Package-Lists \"1\";\nAPT::Periodic::Unattended-Upgrade \"0\";\n";
        Assert.That(await NamesAsync(), Is.EqualTo(new[] { "system-too-old", "updates-by-hand" }));
        Assert.That((await _hardening.ReadAsync(default)).Findings.Select(f => Hardening.NameOf(f.Name)), Does.Contain("system-too-old").And.Not.Contains("updates-by-hand"));

        _apt = "APT::Periodic::Unattended-Upgrade \"1\";\n";
        _folder.File("usr/share/distro-info/ubuntu.csv", $"version,codename,series,created,release,eol\n20.04 LTS,Focal Fossa,focal,2019-10-17,2020-04-23,{_clock.Now.AddDays(2):yyyy-MM-dd}\n");
        Assert.That(await NamesAsync(), Is.Empty);
    }

    [TestCase("""{"HostConfig":{"Privileged":true}}""", "it runs as privileged")]
    [TestCase("""{"HostConfig":{"CapAdd":["NET_ADMIN","CAP_SYS_ADMIN"]}}""", "it has the extra rights SYS_ADMIN")]
    [TestCase("""{"HostConfig":{},"Mounts":[{"Type":"bind","Source":"/var/run/docker.sock","RW":false}]}""", "it can control Docker")]
    [TestCase("""{"HostConfig":{},"Mounts":[{"Type":"bind","Source":"/","RW":true}]}""", "it can write to / of the server")]
    [TestCase("""{"HostConfig":{"PidMode":"host"},"Mounts":[{"Type":"bind","Source":"/","RW":false}]}""", "it sees all programs of the server")]
    [TestCase("""{"HostConfig":{"Privileged":false,"CapAdd":null,"PidMode":""},"Mounts":[{"Type":"bind","Source":"/etc/localtime","RW":true},{"Type":"volume","Source":"/var/lib/docker/volumes/x","RW":true}]}""", null)]
    public void A_container_that_can_take_over_the_server_is_found(string container, string? state) => Assert.That(HardeningChecks.Judge("shop", JsonNode.Parse(container)!)?.State, Is.EqualTo(state));

    [Test]
    public async Task It_runs_once_a_night_and_a_restart_does_not_repeat_it()
    {
        await _hardening.ReadAsync(default);
        await _hardening.ReadAsync(default);
        Assert.That(_runs, Is.EqualTo(1));
        using (var again = Open()) await again.ReadAsync(default);
        Assert.That(_runs, Is.EqualTo(1));

        for (var hour = 0; hour < 48; hour++)
        {
            _clock.Now += TimeSpan.FromHours(1);
            await _hardening.ReadAsync(default);
        }

        Assert.That(_runs, Is.EqualTo(3));
        _clock.Now += TimeSpan.FromDays(5);
        await _hardening.ReadAsync(default);
        await _hardening.ReadAsync(default);
        Assert.That(_runs, Is.EqualTo(4), "it was off for some nights");
    }

    [Test]
    public async Task What_cannot_be_read_is_said_and_does_not_count_as_repaired()
    {
        _ssh = Safe.Replace("passwordauthentication no", "passwordauthentication yes", StringComparison.Ordinal);
        await _hardening.CheckAsync(default);
        _sshFails = true;
        var report = await _hardening.CheckAsync(default);
        Assert.That(report.NotChecked.Single(n => n.StartsWith("SSH", StringComparison.Ordinal)), Does.Contain("no hostkeys available"));
        Assert.That(report.Checked, Does.Not.Contain("SSH"));
        Assert.That(report.Items.Select(i => i.Name), Does.Contain("ssh-password"));
        Assert.That((await _hardening.ReadAsync(default)).Lines.Single(), Does.Contain("could not be read"));
    }

    [Test]
    public async Task What_gets_worse_is_a_new_problem()
    {
        _ssh = Safe.Replace("passwordauthentication no", "passwordauthentication yes", StringComparison.Ordinal).Replace("without-password", "yes", StringComparison.Ordinal);
        async Task<string> KeyAsync() => (await _hardening.ReadAsync(default)).Findings.Single(f => Hardening.NameOf(f.Name) == "ssh-password").Name;
        var before = await KeyAsync();
        await _hardening.CheckAsync(default);
        Assert.That(await KeyAsync(), Is.EqualTo(before));
        _folder.File("etc/shadow", "root:$6$y:20000:0:99999:7:::\nalex:$6$x:20000:0:99999:7:::\n");
        await _hardening.CheckAsync(default);
        Assert.That(await KeyAsync(), Is.Not.EqualTo(before));
    }

    [Test]
    public async Task What_is_intended_is_no_problem_until_it_changes_or_is_taken_back()
    {
        _ssh = Safe.Replace("passwordauthentication no", "passwordauthentication yes", StringComparison.Ordinal);
        async Task<bool> IsProblemAsync() => (await _hardening.ReadAsync(default)).Findings.Any(f => Hardening.NameOf(f.Name) == "ssh-password");
        Assert.That(await IsProblemAsync(), Is.True);
        using var harness = new Harness([new AcceptFindingAction(_hardening, _changes)], new HarnessSettings { DryRun = true }, _audit, _clock);
        var arguments = Args.Of(("finding", "ssh-password"));
        async Task<ActionResult> AcceptAsync() => await harness.ExecuteAsync("accept_finding", arguments, (await harness.PlanAsync("accept_finding", arguments, new ActionContext([]), default)).Preview, new ActionContext([]), "me", default);
        Assert.That((await AcceptAsync()).Succeeded, Is.True);
        Assert.That(await IsProblemAsync(), Is.False);
        Assert.That(_hardening.Current!.Items.Single(i => i.Name == "ssh-password").IsAccepted, Is.True);
        Assert.That(async () => await harness.PlanAsync("accept_finding", arguments, new ActionContext([]), default), Throws.TypeOf<RejectedException>());

        _folder.File("etc/passwd", "root:x:0:0:root:/root:/bin/bash\nalex:x:1000:1000::/home/alex:/bin/bash\nbob:x:1001:1001::/home/bob:/bin/bash\n");
        _folder.File("etc/shadow", "root:*:20000:0:99999:7:::\nalex:$6$x:20000:0:99999:7:::\nbob:$6$z:20000:0:99999:7:::\n");
        await _hardening.CheckAsync(default);
        Assert.That(await IsProblemAsync(), Is.True, "one more account");
        Assert.That((await AcceptAsync()).Succeeded, Is.True);
        Assert.That(await IsProblemAsync(), Is.False);
        Assert.That(_changes.All, Has.Count.EqualTo(1));
        await _changes.UndoAsync(_changes.All[0].Id, "me", default);
        Assert.That(await IsProblemAsync(), Is.True);
    }
}
