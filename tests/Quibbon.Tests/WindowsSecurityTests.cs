using System.Text;
using System.Text.Json.Nodes;
using Quibbon.Attacks;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Security;

namespace Quibbon.Tests;

public class WindowsSecurityTests
{
    private const string People = """
        {"users":[{"name":"Administrator","sid":"S-1-5-21-1-2-3-500","on":true,"password":true},{"name":"Gast","sid":"S-1-5-21-1-2-3-501","on":false,"password":false},{"name":"bob","sid":"S-1-5-21-1-2-3-1005","on":true,"password":true}],
         "groups":[{"id":"S-1-5-32-544","name":"Administratoren","members":[{"path":"WinNT://WORKGROUP/WEB1/Administrator","sid":"S-1-5-21-1-2-3-500"},{"path":"WinNT://CORP/Domain Admins","sid":"S-1-5-21-9-9-9-512"}]},
                   {"id":"S-1-5-32-555","name":"Remotedesktopbenutzer","members":[{"path":"WinNT://WORKGROUP/WEB1/bob","sid":"S-1-5-21-1-2-3-1005"}]}]}
        """;
    private const string RdpRule = "v2.31|Action=Allow|Active=TRUE|Dir=In|Protocol=6|LPort=3389|App=%SystemRoot%\\system32\\svchost.exe|Svc=termservice|Name=@FirewallAPI.dll,-28775|";
    private static readonly string Svchost = Path.Combine(Environment.SystemDirectory, "svchost.exe");

    private TempFolder _folder = null!;
    private FakeClock _clock = null!;
    private AuditLog _audit = null!;
    private ServerChanges _changes = null!;
    private string _people = People, _ports = "", _virus = "", _smb = "";
    private List<string> _rules = [];
    private WallProfile _profile = new("Public", true, true, false);
    private WindowsSetup _setup = null!;

    [SetUp]
    public void SetUp()
    {
        (_folder, _clock) = (new TempFolder(), new FakeClock { Now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero) });
        _audit = new AuditLog(Path.Combine(_folder.Path, "audit"), _clock);
        _changes = new ServerChanges(new FakeRunner(), new FreeRunner(new FakeRunner()), new DockerClient(new HttpClient()), _audit, _clock, Path.Combine(_folder.Path, "changes.json"));
        (_people, _ports, _virus, _smb) = (People, Listening(("0.0.0.0", 3389, "svchost", Svchost, "TermService"), ("127.0.0.1", 6379, "redis", "C:\\redis.exe", "Redis")), """{"on":true,"mode":"Normal","age":0}""", """{"old":false}""");
        (_rules, _profile, _setup) = ([RdpRule + "RA4=203.0.113.10|"], new WallProfile("Public", true, true, false), new WindowsSetup(3389, true, 10, true, 20348, "ServerStandard", false));
    }

    [TearDown]
    public void TearDown()
    {
        _changes.Dispose();
        _folder.Dispose();
    }

    private static string Listening(params (string Address, int Port, string Program, string Path, string Service)[] all) =>
        new JsonObject { ["ports"] = new JsonArray([.. all.Select(a => new JsonObject { ["address"] = a.Address, ["port"] = a.Port, ["program"] = a.Program, ["path"] = a.Path, ["services"] = a.Service.Length == 0 ? [] : new JsonArray(a.Service) })]) }.ToJsonString();

    private WindowsShell Shell => new(new FakeRunner((_, arguments) =>
    {
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1]));
        return new ProcessResult(0, script.Contains("Get-LocalUser", StringComparison.Ordinal) ? _people : script.Contains("Get-NetTCPConnection", StringComparison.Ordinal) ? _ports : script.Contains("WinDefend", StringComparison.Ordinal) ? _virus : _smb, "");
    }));

    private WindowsWall Wall() => new([_profile, new WallProfile("Domain", false, false, true)], _rules);

    private WindowsAccess Access => new(Shell, Wall, _folder.Path);

    private async Task<HardeningReport> TestAsync(Settings? settings = null) => await new WindowsHardeningChecks(Shell, Access, _changes, settings ?? new Settings(), _clock, () => _setup, Wall).RunAsync(null, default);

    private async Task<List<string>> NamesAsync() => [.. (await TestAsync()).Items.Select(i => i.Name)];

    [Test]
    public void The_firewall_is_read_from_its_rules()
    {
        Listener At(int port, string program = "C:\\shop.exe", params string[] services) => new("0.0.0.0", port, "shop", program, services);
        Reach Of(Listener listener, params string[] rules) => new WindowsWall([_profile], rules).ReachOf(listener);
        const string Start = "v2.31|Action=Allow|Active=TRUE|Dir=In|";
        Assert.That(Of(At(80)), Is.EqualTo(Reach.Nobody));
        Assert.That(Of(At(80), Start + "Protocol=6|LPort=80|LPort=443|"), Is.EqualTo(Reach.Everybody));
        Assert.That(Of(At(8085), Start + "Protocol=6|LPort2_10=8080-8090|"), Is.EqualTo(Reach.Everybody));
        Assert.That(Of(At(80), Start + "Protocol=6|LPort=80|RA4=LocalSubnet|"), Is.EqualTo(Reach.Some));
        Assert.That(Of(At(80), Start + "Protocol=17|LPort=80|"), Is.EqualTo(Reach.Nobody), "UDP");
        Assert.That(Of(At(80), Start + "Protocol=6|Profile=Private|LPort=80|"), Is.EqualTo(Reach.Nobody), "another network");
        Assert.That(Of(At(80), Start.Replace("TRUE", "FALSE", StringComparison.Ordinal) + "Protocol=6|LPort=80|"), Is.EqualTo(Reach.Nobody), "switched off");
        Assert.That(Of(At(80), Start + "App=C:\\Shop.exe|"), Is.EqualTo(Reach.Everybody), "every port of a program");
        Assert.That(Of(At(80), Start + "App=C:\\other.exe|"), Is.EqualTo(Reach.Nobody));
        Assert.That(Of(At(3389, Svchost, "TermService"), RdpRule), Is.EqualTo(Reach.Everybody));
        Assert.That(Of(At(3389, Svchost, "Schedule"), RdpRule), Is.EqualTo(Reach.Nobody), "another service in the same program");
        Assert.That(Of(At(80), Start + "Protocol=6|LPort=80|", "v2.31|Action=Block|Active=TRUE|Dir=In|RA4=203.0.113.9|"), Is.EqualTo(Reach.Everybody), "one blocked address");
        Assert.That(Of(At(80), Start + "Protocol=6|LPort=80|", "v2.31|Action=Block|Active=TRUE|Dir=In|Protocol=6|LPort=80|"), Is.EqualTo(Reach.Nobody), "a closed port");
        Assert.That(Of(new Listener("::", 3389, "svchost", "", ["TermService"]), RdpRule), Is.EqualTo(Reach.Everybody), "a protected program");
        Assert.That(Of(At(80), Start + "Protocol=6|LPort=80|TTK2_27=UPnP|"), Is.EqualTo(Reach.Nobody), "a device nearby");
        Assert.That(Of(At(80), Start + "LA4=100.64.0.1|"), Is.EqualTo(Reach.Some), "only over a VPN");
        _profile = _profile with { IsOn = false };
        Assert.That(Of(At(80)), Is.EqualTo(Reach.Everybody));
    }

    [Test]
    public void Accounts_are_known_by_their_ids_in_every_language()
    {
        var all = WindowsAccess.Accounts(JsonNode.Parse(People)!, (_, _) => []);
        Assert.That(all.Select(a => a.Name), Is.EqualTo(new[] { "Administrator", "Gast", "bob", @"CORP\Domain Admins" }));
        Assert.That(all[0], Has.Property("IsWayIn").True.And.Property("Id").EqualTo(500));
        Assert.That(all[1].CanSignIn, Is.False);
        Assert.That(all[2].AdminBy, Is.Empty);
        Assert.That(all[2].RemoteBy, Is.EqualTo(new[] { "Remotedesktopbenutzer" }));
        Assert.That(all[3].AdminBy, Is.EqualTo(new[] { "group Administratoren" }));
    }

    [Test]
    public async Task What_comes_later_is_reported()
    {
        var watch = new SecurityWatch(new Settings(), Access, new KnownAccess(Path.Combine(_folder.Path, "access.json")), _changes);
        var first = await watch.ReadAsync(default);
        Assert.That(first.Findings, Is.Empty);
        Assert.That(first.Lines.Single(), Is.EqualTo("Ways in: 3 accounts, 2 administrators, 0 SSH keys, 1 open ports"));

        _people = People.Replace("""{"path":"WinNT://CORP/Domain Admins""", """{"path":"WinNT://WORKGROUP/WEB1/bob","sid":"S-1-5-21-1-2-3-1005"},{"path":"WinNT://CORP/Domain Admins""", StringComparison.Ordinal);
        _ports = Listening(("0.0.0.0", 3389, "svchost", Svchost, "TermService"), ("::", 8080, "shop", "C:\\shop.exe", ""), ("0.0.0.0", 9000, "hidden", "C:\\hidden.exe", ""));
        _rules.Add("v2.31|Action=Allow|Active=TRUE|Dir=In|Protocol=6|LPort=8080|");
        Assert.That((await watch.ReadAsync(default)).Findings.Select(f => f.Title), Is.EquivalentTo(new[] { "bob is an administrator now", "Port 8080 is open now" }));
    }

    [Test]
    public async Task SSH_keys_of_administrators_are_known()
    {
        _folder.File("ssh/administrators_authorized_keys", "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIGJ1Yg== anna@laptop\n");
        Assert.That((await Access.FactsAsync(default)).Select(f => f.Text), Has.One.Contains("(anna@laptop) opens Administrator"));
    }

    [Test]
    public async Task A_well_kept_Windows_has_no_findings()
    {
        var report = await TestAsync();
        Assert.That(report.Items, Is.Empty);
        Assert.That(report.NotChecked, Is.Empty);
        Assert.That(report.Checked, Has.Count.EqualTo(7));
    }

    [Test]
    public async Task Remote_desktop_for_everybody_is_important()
    {
        _rules = [RdpRule];
        Assert.That(await NamesAsync(), Is.EqualTo(new[] { "rdp-open" }));
        _setup = _setup with { AsksFirst = false, LocksAfter = 0 };
        var items = (await TestAsync()).Items;
        Assert.That(items.Select(i => i.Name), Is.EqualTo(new[] { "rdp-no-nla", "no-lockout", "rdp-open" }));
        Assert.That(items[1].Level, Is.EqualTo(HardeningLevel.Important));
        _rules = [];
        Assert.That((await TestAsync()).Items.Single(), Has.Property("Name").EqualTo("no-lockout").And.Property("Level").EqualTo(HardeningLevel.Tip), "nobody can guess from outside");
    }

    [Test]
    public async Task Databases_do_not_belong_on_the_internet()
    {
        _ports = Listening(("0.0.0.0", 1433, "sqlservr", "C:\\sqlservr.exe", "MSSQLSERVER"), ("0.0.0.0", 50123, "sqlservr", "C:\\sqlservr.exe", "MSSQL$SHOP"), ("10.0.0.5", 5985, "System", "System", ""), ("0.0.0.0", 443, "System", "System", ""), ("0.0.0.0", 445, "System", "System", ""));
        _rules = ["v2.31|Action=Allow|Active=TRUE|Dir=In|Protocol=6|", "v2.31|Action=Block|Active=TRUE|Dir=In|Protocol=6|LPort=445|"];
        Assert.That(await NamesAsync(), Is.EqualTo(new[] { "port-1433", "port-50123" }));
        var settings = new Settings();
        settings.Monitor.Security.IgnorePorts = [1433, 50123];
        Assert.That((await TestAsync(settings)).Items, Is.Empty);
    }

    [Test]
    public async Task A_firewall_that_is_off_or_open_is_found()
    {
        _ports = Listening();
        _profile = _profile with { IsOn = false };
        Assert.That((await TestAsync()).Items.Single().State, Is.EqualTo("off: public"));
        _profile = new WallProfile("Public", true, true, true);
        Assert.That(await NamesAsync(), Is.EqualTo(new[] { "firewall-lets-in" }));
    }

    [Test]
    public async Task Defender_guest_and_old_file_sharing_are_looked_at()
    {
        _people = People.Replace("""-501","on":false""", """-501","on":true""", StringComparison.Ordinal);
        (_virus, _smb) = ("""{"on":true,"mode":"Normal","age":12}""", """{"old":true}""");
        Assert.That(await NamesAsync(), Is.EqualTo(new[] { "guest-account", "old-virus-protection", "smb1" }));
        _virus = """{"on":false}""";
        Assert.That(await NamesAsync(), Does.Contain("no-virus-protection"));
        _virus = """{"on":false,"mode":"Passive Mode","age":0}""";
        Assert.That(await NamesAsync(), Does.Not.Contain("no-virus-protection"), "another program does it");
    }

    [TestCase(true, 14393, "ServerStandard", "2026-10-01", "")]
    [TestCase(true, 14393, "ServerStandard", "2027-01-01", "system-soon-too-old")]
    [TestCase(true, 14393, "ServerStandard", "2027-01-13", "system-too-old")]
    [TestCase(true, 7601, "ServerStandard", "2026-03-01", "system-too-old")]
    [TestCase(true, 99999, "ServerStandard", "2026-03-01", "")]
    [TestCase(false, 26100, "Professional", "2027-01-01", "system-too-old")]
    [TestCase(false, 26100, "Enterprise", "2027-01-01", "")]
    [TestCase(false, 19045, "EnterpriseS", "2027-01-01", "")]
    public async Task The_end_of_the_updates_is_known(bool isServer, int build, string edition, string day, string found)
    {
        _clock.Now = DateTimeOffset.Parse(day + "T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _setup = _setup with { IsServer = isServer, Build = build, Edition = edition };
        Assert.That(string.Join(',', await NamesAsync()), Is.EqualTo(found));
    }

    [Test]
    public void Remote_desktop_logins_count_as_logins()
    {
        static string Event(string user, string address) => $"<Event><System><TimeCreated SystemTime='2026-12-26T10:00:00.000Z'/></System><UserData><EventXML><User>{user}</User><SessionID>2</SessionID><Address>{address}</Address></EventXML></UserData></Event>";
        var logins = RemoteDesktop.Read(Event(@"WEB1\bob", "203.0.113.9") + Event(@"WEB1\bob", "LOCAL"));
        Assert.That(logins.Single(), Is.EqualTo(new Login(new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero), "203.0.113.9", true, @"WEB1\bob", "remote desktop")));
        Assert.That(FailedLoginsProbe.CountWindows(logins), Does.Contain("Failed Windows logins: 0").And.Contain(@"WEB1\bob from 203.0.113.9: 1"));
        // Somebody who guessed for long and then got in is the worst that can happen.
        var guesses = Enumerable.Range(1, 60).Select(i => new Login(logins[0].At.AddMinutes(-i), "203.0.113.9", false));
        Assert.That(AttackRules.Find([.. guesses, .. logins], [], new AttackSettings { Enabled = true }, _ => false, logins[0].At.AddMinutes(1)).Single().GotIn, Is.True);
    }

    /// <summary>The questions themselves, to the Windows that runs the tests. They only read.</summary>
    [Test]
    [Platform("Win")]
    public async Task This_Windows_answers()
    {
        var shell = new WindowsShell(new ProcessRunner());
        var access = new WindowsAccess(shell);
        var (facts, report) = (access.FactsAsync(default), new WindowsHardeningChecks(shell, access, _changes, new Settings(), TimeProvider.System).RunAsync(null, default));
        await Task.WhenAll(facts, report);
        TestContext.Out.WriteLine(Hardening.Describe(await report));
        foreach (var group in (await facts).GroupBy(f => f.Id.Split(':', '/') is [var kind, _, var what, ..] ? $"{kind}/{what}" : "port")) TestContext.Out.WriteLine($"{group.Key}: {group.Count()}");
        Assert.That((await facts).Any(f => f.Id.EndsWith("/login", StringComparison.Ordinal)), Is.True);
        Assert.That((await report).Checked, Does.Contain("remote desktop").And.Contain("firewall").And.Contain("open ports").And.Contain("accounts"));
    }
}
