using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Security;

namespace Quibbon.Tests;

public class SecurityTests
{
    private const string AlexKey = "AAAAC3NzaC1lZDI1NTE5AAAAIAlexAlexAlexAlexAlexAlexAlexAlexAlexAlexAle", BobKey = "AAAAC3NzaC1lZDI1NTE5AAAAIBobBobBobBobBobBobBobBobBobBobBobBobBobBobB";

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private AuditLog _audit = null!;
    private string _ports = "";
    private AccessReader _reader = null!;
    private KnownAccess _known = null!;
    private ServerChanges _changes = null!;
    private SecurityWatch _watch = null!;
    private FakeRunner _runner = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _folder.File("etc/passwd", "root:x:0:0:root:/root:/bin/bash\nwww-data:x:33:33::/var/www:/usr/sbin/nologin\nalex:x:1000:1000::/home/alex:/bin/bash\nbob:x:1001:1001::/home/bob:/bin/sh\n");
        _folder.File("etc/shadow", "root:*:20000:0:99999:7:::\nwww-data:*:20000:0:99999:7:::\nalex:$6$x:20000:0:99999:7:::\nbob:!:20000:0:99999:7:::\n");
        _folder.File("etc/group", "root:x:0:\nsudo:x:27:alex\n");
        _folder.File("etc/sudoers", "root ALL=(ALL:ALL) ALL\n");
        _folder.File("home/alex/.ssh/authorized_keys", $"# mine\nssh-ed25519 {AlexKey} alex@laptop\n");
        _ports = "LISTEN 0 4096 127.0.0.53%lo:53 0.0.0.0:* users:((\"systemd-resolve\",pid=1,fd=1))\nLISTEN 0 128 0.0.0.0:22 0.0.0.0:* users:((\"sshd\",pid=2,fd=3))\nLISTEN 0 128 [::]:22 [::]:* users:((\"sshd\",pid=2,fd=4))\nLISTEN 0 5 [::1]:631 [::]:* users:((\"cupsd\",pid=3,fd=4))\n";
        _runner = new FakeRunner((file, _) => new ProcessResult(0, file == "ss" ? _ports : "", ""));
        _reader = new AccessReader(_runner, new DockerClient(new HttpClient()), _clock, _folder.Path);
        _known = new KnownAccess(Path.Combine(_folder.Path, "access.json"));
        _audit = new AuditLog(Path.Combine(_folder.Path, "audit"), _clock);
        _changes = new ServerChanges(_runner, new FreeRunner(_runner), new DockerClient(new HttpClient()), _audit, _clock, Path.Combine(_folder.Path, "changes.json"));
        _watch = new SecurityWatch(new Settings { Monitor = { Security = { IgnorePorts = [9999] } }, Phone = { Url = "https://sre.example.com:5443" } }, _reader, _known, _changes);
    }

    [TearDown]
    public void TearDown()
    {
        _changes.Dispose();
        _folder.Dispose();
    }

    private async Task<List<string>> TitlesAsync() => (await _watch.ReadAsync(default)).Findings.Select(f => f.Title).ToList();

    private static Task<ActionPlan> Plan(IServerAction action, params (string, string)[] arguments) => action.PlanAsync(Arguments.Check(action.Parameters, Args.Of(arguments)), new ActionContext([]), default);

    [Test]
    public async Task The_ports_of_quibbon_itself_are_no_news_but_another_program_there_is()
    {
        await _watch.ReadAsync(default);
        _ports += "LISTEN 0 5 *:5089 *:* users:((\"quibbon\",pid=9,fd=4))\nLISTEN 0 5 *:5443 *:* users:((\"quibbon\",pid=9,fd=5))\n";
        Assert.That(await TitlesAsync(), Is.Empty);
        _ports = _ports.Replace("*:5443 *:* users:((\"quibbon\"", "*:5443 *:* users:((\"nc\"", StringComparison.Ordinal) + "LISTEN 0 5 *:5444 *:* users:((\"quibbon\",pid=9,fd=6))\n";
        Assert.That(await TitlesAsync(), Is.EquivalentTo(new[] { "Port 5443 is open now", "Port 5444 is open now" }));
    }

    [Test]
    public async Task The_port_for_clients_is_no_news_also_when_systemd_opened_it_but_another_program_there_is()
    {
        const string Systemd = ",(\"systemd\",pid=1,fd=49)";
        foreach (var (url, port, systemd) in new[] { ("https://care.example.com:5444", 5444, ""), ("https://care.example.com", 443, Systemd), ("https://care.example.com:443", 443, "") })
        {
            using var folder = new TempFolder();
            var known = new KnownAccess(Path.Combine(folder.Path, "access.json"));
            _watch = new SecurityWatch(new Settings { ClientAccess = { Url = url } }, _reader, known, _changes);
            var before = _ports;
            await _watch.ReadAsync(default);
            _ports = $"{before}LISTEN 0 5 *:{port} *:* users:((\"quibbon\",pid=9,fd=4){systemd})\n";
            Assert.That(await TitlesAsync(), Is.Empty, url);
            foreach (var other in new[] { "((\"nc\",pid=8,fd=4))", "((\"systemd\",pid=1,fd=49))", "((\"nc\",pid=8,fd=4),(\"quibbon\",pid=9,fd=4))" })
            {
                _ports = $"{before}LISTEN 0 5 *:{port} *:* users:{other}\n";
                Assert.That(await TitlesAsync(), Is.EqualTo(new[] { $"Port {port} is open now" }), other);
            }

            // Its own port only, and not every port that systemd opens for it.
            _ports = $"{before}LISTEN 0 5 *:8443 *:* users:((\"quibbon\",pid=9,fd=4){systemd})\n";
            Assert.That(await TitlesAsync(), Is.EqualTo(new[] { "Port 8443 is open now" }));
            _ports = before;
        }
    }

    [Test]
    public async Task Behind_a_web_server_the_port_for_clients_is_news_as_soon_as_others_reach_it()
    {
        using var folder = new TempFolder();
        _watch = new SecurityWatch(new Settings { ClientAccess = { Url = "https://care.example.com", BehindPort = 5444 } }, _reader, new KnownAccess(Path.Combine(folder.Path, "access.json")), _changes);
        await _watch.ReadAsync(default);
        _ports += "LISTEN 0 512 127.0.0.1:5444 0.0.0.0:* users:((\"quibbon\",pid=9,fd=4))\nLISTEN 0 512 [::1]:5444 [::]:* users:((\"quibbon\",pid=9,fd=5))\n";
        Assert.That(await TitlesAsync(), Is.Empty);
        // Quibbon does not open the public one here, so whoever does is looked at like any other program.
        _ports = _ports.Replace("127.0.0.1:5444", "*:5444", StringComparison.Ordinal) + "LISTEN 0 511 *:443 *:* users:((\"quibbon\",pid=9,fd=6))\n";
        Assert.That(await TitlesAsync(), Is.EquivalentTo(new[] { "Port 443 is open now", "Port 5444 is open now" }));
    }

    [Test]
    public async Task What_is_there_at_first_is_known_and_everything_after_it_is_new()
    {
        var first = await _watch.ReadAsync(default);
        Assert.That(first.Findings, Is.Empty);
        Assert.That(first.Lines.Single(), Is.EqualTo("Ways in: 3 accounts, 2 administrators, 1 SSH keys, 1 open ports"));

        _folder.File("etc/group", "root:x:0:\nsudo:x:27:alex,bob\n");
        _folder.File("home/alex/.ssh/authorized_keys", $"ssh-ed25519 {AlexKey} alex@laptop\nfrom=\"10.0.0.1\",no-pty ssh-ed25519 {BobKey} who knows\n");
        _folder.File("etc/sudoers.d/extra", "bob ALL=(ALL) NOPASSWD:ALL\n");
        _ports += "LISTEN 0 5 *:8080 *:* users:((\"nc\",pid=9,fd=4))\nLISTEN 0 5 *:9999 *:* users:((\"nc\",pid=9,fd=5))\nLISTEN 0 5 *:41234 *:* users:((\"random\",pid=8,fd=4))\n";
        Assert.That(await TitlesAsync(), Is.EquivalentTo(new[] { "There is a new SSH key for alex", "bob is an administrator now", "The sudo rules in extra have changed", "Port 8080 is open now", "The program random has opened a port" }));
        // Also after a restart of Quibbon.
        Assert.That((await new SecurityWatch(new Settings(), _reader, new KnownAccess(Path.Combine(_folder.Path, "access.json")), _changes).ReadAsync(default)).Findings, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task Only_what_was_shown_is_accepted_and_also_in_a_dry_run()
    {
        await TitlesAsync();
        _ports += "LISTEN 0 5 *:8080 *:* users:((\"nc\",pid=9,fd=4))\n";
        using var harness = new Harness([new AcceptChangeAction(_watch, _known)], new HarnessSettings { DryRun = true }, _audit, _clock);
        var arguments = Args.Of(("change", "port:8080"));
        var plan = await harness.PlanAsync("accept_change", arguments, new ActionContext([]), default);
        Assert.That(plan.Preview, Does.Contain("Port 8080 is open for other machines, by the program nc"));

        _ports = _ports.Replace("\"nc\"", "\"other\"", StringComparison.Ordinal);
        Assert.That((await harness.ExecuteAsync("accept_change", arguments, plan.Preview, new ActionContext([]), "me", default)).Succeeded, Is.False);
        plan = await harness.PlanAsync("accept_change", arguments, new ActionContext([]), default);
        Assert.That((await harness.ExecuteAsync("accept_change", arguments, plan.Preview, new ActionContext([]), "me", default)).Message, Is.EqualTo("Quibbon knows this now."));
        Assert.That(await TitlesAsync(), Is.Empty);
    }

    [Test]
    public void The_last_way_in_stays_open()
    {
        var alex = AccessReader.ParseKeys($"ssh-ed25519 {AlexKey} x", "f").Single().Fingerprint;
        Assert.That(() => Plan(new LockAccountAction(_reader, _changes, _known), ("account", "alex")), Throws.TypeOf<RejectedException>().With.Message.Contains("last administrator"));
        Assert.That(() => Plan(new LockAccountAction(_reader, _changes, _known), ("account", "root")), Throws.TypeOf<RejectedException>());
        Assert.That(() => Plan(new LockAccountAction(_reader, _changes, _known), ("account", "--help")), Throws.TypeOf<RejectedException>());
        Assert.That(() => Plan(new DisableKeyAction(_reader, _changes, _known), ("account", "alex"), ("key", alex)), Throws.TypeOf<RejectedException>().With.Message.Contains("last SSH key"));

        // A key of somebody without rights does not help.
        _folder.File("home/bob/.ssh/authorized_keys", $"ssh-ed25519 {BobKey} bob\n");
        Assert.That(() => Plan(new DisableKeyAction(_reader, _changes, _known), ("account", "alex"), ("key", alex)), Throws.TypeOf<RejectedException>());
        _folder.File("etc/group", "sudo:x:27:alex,bob\n");
        Assert.DoesNotThrowAsync(() => Plan(new DisableKeyAction(_reader, _changes, _known), ("account", "alex"), ("key", alex)));
        Assert.DoesNotThrowAsync(() => Plan(new LockAccountAction(_reader, _changes, _known), ("account", "alex")));
    }

    [Test]
    public async Task The_ports_of_ssh_and_quibbon_stay_open()
    {
        _ports += "LISTEN 0 5 *:5089 *:* users:((\"quibbon\",pid=9,fd=4))\nLISTEN 0 5 *:2222 *:* users:((\"systemd\",pid=1,fd=4))\nLISTEN 0 5 *:8080 *:* users:((\"nc\",pid=9,fd=4))\n";
        var action = new ClosePortAction(new Settings(), _reader, _changes, _known, new FakeFirewall());
        foreach (var port in new[] { "22", "5089", "2222", "631" }) Assert.That(() => Plan(action, ("port", port)), Throws.TypeOf<RejectedException>(), port);
        Assert.That((await Plan(action, ("port", "8080"))).Preview, Does.StartWith("Close port 8080 for all other machines, by the program nc."));
    }

    [Test]
    public async Task A_change_that_fails_leaves_nothing_behind()
    {
        using var changes = new ServerChanges(new FakeRunner((_, arguments) => new ProcessResult(arguments.Contains("-I") || arguments.Contains("-C") ? 1 : 0, "", "no")), new FreeRunner(_runner), new DockerClient(new HttpClient()), _audit, _clock, Path.Combine(_folder.Path, "c.json"));
        Assert.That(() => changes.MakeAsync(ChangeKind.ClosedPort, "8080", "x", [], default), Throws.TypeOf<ActionFailedException>());
        Assert.That(changes.All, Is.Empty);
        Assert.That(await changes.UndoAsync("x", "ale", default), Is.False);
    }

    [Test]
    public void Without_iptables_no_port_is_listed_as_closed()
    {
        using var changes = new ServerChanges(new FakeRunner((_, _) => throw new ProcessFailedException("Cannot start iptables", notStarted: true)), new FreeRunner(_runner), new DockerClient(new HttpClient()), _audit, _clock, Path.Combine(_folder.Path, "c.json"));
        Assert.That(() => changes.MakeAsync(ChangeKind.ClosedPort, "8080", "x", [], default), Throws.TypeOf<ProcessFailedException>());
        Assert.That(changes.All, Is.Empty);

        _ports += "LISTEN 0 5 *:8080 *:* users:((\"nc\",pid=9,fd=4))\n";
        Assert.That(() => Plan(new ClosePortAction(new Settings(), _reader, _changes, _known, new FakeFirewall { IsMissing = true }), ("port", "8080")), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public async Task Sessions_of_people_are_listed()
    {
        var runner = new FakeRunner((_, arguments) => new ProcessResult(0, arguments[0] == "list-sessions" ? "  5 1000 alex - 99 user pts/0 no -\n c1 0 root - 1 manager - no -\n"
            : "Id=5\nName=alex\nTimestamp=Fri 2026-12-25 09:00:00 UTC\nTTY=pts/0\nRemoteHost=203.0.113.9\nService=sshd\nClass=user\nState=active\n\nId=c1\nName=root\nClass=manager\nState=active\n", ""));
        var session = (await new AccessReader(runner, new DockerClient(new HttpClient()), _clock, _folder.Path).SessionsAsync(default)).Single();
        Assert.That((session.Id, session.User, session.From), Is.EqualTo(("5", "alex", "203.0.113.9")));
    }

    [Test]
    public void A_container_gets_its_names_in_the_network_back()
    {
        var networks = IsolateContainerAction.NetworksOf(JsonNode.Parse("""{"NetworkSettings":{"Networks":{"shop":{"Aliases":["db"],"IPAddress":"172.18.0.2","IPAMConfig":{"IPv4Address":"172.18.0.2"}}}}}""")!);
        Assert.That(networks["shop"], Does.Contain("\"db\"").And.Contain("IPv4Address").And.Not.Contain("IPAddress\""));
    }
}
