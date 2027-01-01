using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Quibbon.Attacks;
using Quibbon.Platform;
using Quibbon.Probes;
using static Quibbon.Platform.WindowsShell;

namespace Quibbon.Security;

/// <summary>Who can come into this Windows server, and through which ports.</summary>
/// <param name="wall">For tests: the firewall.</param>
/// <param name="programData">For tests: where the settings of OpenSSH are.</param>
public sealed class WindowsAccess(WindowsShell shell, Func<WindowsWall>? wall = null, string? programData = null) : IAccess
{
    /// <summary>The groups have another name in each language, but the same id. A domain controller has no accounts of its own.</summary>
    private const string AccountScript = """
        $isDomain = (Get-CimInstance Win32_ComputerSystem).DomainRole -ge 4
        $users = @(); if (-not $isDomain) { $users = @(Get-LocalUser | ForEach-Object { @{ name = $_.Name; sid = $_.SID.Value; on = $_.Enabled -and -not ($_.AccountExpires -and $_.AccountExpires -lt (Get-Date)); password = [bool]$_.PasswordLastSet } }) }
        $groups = @(foreach ($id in 'S-1-5-32-544', 'S-1-5-32-555', 'S-1-5-32-580') {
            try { $name = (New-Object Security.Principal.SecurityIdentifier $id).Translate([Security.Principal.NTAccount]).Value.Split('\')[-1] } catch { continue }
            $members = @(([ADSI]"WinNT://$env:COMPUTERNAME/$name,group").Invoke('Members') | ForEach-Object {
                $type = $_.GetType()
                @{ path = "$($type.InvokeMember('ADsPath', 'GetProperty', $null, $_, $null))"; sid = (New-Object Security.Principal.SecurityIdentifier ($type.InvokeMember('objectSid', 'GetProperty', $null, $_, $null)), 0).Value } })
            @{ id = $id; name = $name; members = $members } })
        @{ users = $users; groups = $groups }
        """;

    private const string PortScript = """
        $services = @{}; Get-CimInstance Win32_Service -Filter "State='Running'" | ForEach-Object { $services[[int]$_.ProcessId] += @($_.Name) }
        $programs = @{}; Get-Process | ForEach-Object { $programs[$_.Id] = $_ }
        @{ ports = @(Get-NetTCPConnection -State Listen | ForEach-Object { $id = [int]$_.OwningProcess; @{ address = $_.LocalAddress; port = $_.LocalPort; program = $programs[$id].ProcessName; path = $(if ($id -eq 4) { 'System' } else { "$($programs[$id].Path)" }); services = @($services[$id] | Where-Object { $_ }) } }) }
        """;

    private const string Administrators = "S-1-5-32-544";
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(60);

    /// <summary>Windows needs seconds for the answer.</summary>
    public TimeSpan Every => TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<UserAccount>> AccountsAsync(CancellationToken cancellation) => Accounts(await shell.AskAsync(AccountScript, Slow, cancellation), KeysOf);

    /// <param name="keys">The SSH keys of an account, by its id.</param>
    internal static IReadOnlyList<UserAccount> Accounts(JsonNode answer, Func<string, bool, IReadOnlyList<SshKey>> keys)
    {
        var groups = ListOf(answer, "groups").Select(g => (Id: TextOf(g, "id"), Name: TextOf(g, "name"), Members: ListOf(g, "members").ToList())).ToList();
        bool IsIn((string Id, string Name, List<JsonNode> Members) group, string sid) => group.Members.Exists(m => TextOf(m, "sid") == sid);
        List<string> AdminBy(string sid) => [.. groups.Where(g => g.Id == Administrators && IsIn(g, sid)).Select(g => $"group {g.Name}")];
        var accounts = ListOf(answer, "users").Select(u =>
        {
            var (sid, admin) = (TextOf(u, "sid"), AdminBy(TextOf(u, "sid")));
            return new UserAccount(TextOf(u, "name"), IdOf(sid), "", HasShell: true, TextOf(u, "on") != "true", TextOf(u, "password") == "true", admin, keys(sid, admin.Count > 0)) { RemoteBy = [.. groups.Where(g => g.Id != Administrators && IsIn(g, sid)).Select(g => g.Name)] };
        }).ToList();
        var own = ListOf(answer, "users").Select(u => TextOf(u, "sid")).ToHashSet();
        // Accounts and groups of the domain that have rights here.
        accounts.AddRange(groups.SelectMany(g => g.Members).DistinctBy(m => TextOf(m, "sid")).Where(m => !own.Contains(TextOf(m, "sid"))).Select(m =>
            new UserAccount(NameOf(TextOf(m, "path"), TextOf(m, "sid")), -1, "", HasShell: true, IsExpired: false, HasPassword: true, AdminBy(TextOf(m, "sid")), []) { RemoteBy = [.. groups.Where(g => g.Id != Administrators && IsIn(g, TextOf(m, "sid"))).Select(g => g.Name)] }));
        return accounts;
    }

    private static int IdOf(string sid) => int.TryParse(sid.AsSpan(sid.LastIndexOf('-') + 1), CultureInfo.InvariantCulture, out var id) ? id : -1;

    /// <summary><c>WinNT://CORP/Domain Admins</c>. One that was deleted has only its id.</summary>
    private static string NameOf(string path, string sid) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [_, .., var domain, var name] ? $"{domain}\\{name}" : sid;

    private IReadOnlyList<SshKey> KeysOf(string sid, bool isAdmin)
    {
        var data = programData ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!Directory.Exists(Path.Combine(data, "ssh"))) return [];
        // With the usual settings, those of administrators are all in one file.
        var files = isAdmin ? [Path.Combine(data, "ssh", "administrators_authorized_keys")] : new List<string>();
        if (OperatingSystem.IsWindows())
            using (var profile = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}"))
                if (profile?.GetValue("ProfileImagePath") is string home) files.Add(Path.Combine(home, ".ssh", "authorized_keys"));
        return files.SelectMany(AccessReader.KeysIn).ToList();
    }

    /// <summary>Everything that listens for other machines, whether the firewall lets somebody in or not.</summary>
    public async Task<IReadOnlyList<Listener>> ListenersAsync(CancellationToken cancellation) =>
        ListOf(await shell.AskAsync(PortScript, Slow, cancellation), "ports").Select(p => new Listener(TextOf(p, "address"), (int)NumberOf(p, "port"), TextOf(p, "program"), TextOf(p, "path"), [.. ListOf(p, "services").Select(s => s.ToString()).Order(StringComparer.Ordinal)]))
            .Where(l => !(IPAddress.TryParse(l.Address.Split('%')[0], out var at) && IPAddress.IsLoopback(at))).ToList();

    public async Task<IReadOnlyList<OpenPort>> PortsAsync(CancellationToken cancellation, bool onlyPublic = false)
    {
        var now = (wall ?? WindowsWall.Read)();
        return (await ListenersAsync(cancellation)).Where(l => now.ReachOf(l) is var reach && (onlyPublic ? reach == Reach.Everybody && !AccessReader.IsPrivate(l.Address) : reach != Reach.Nobody))
            .DistinctBy(l => l.Port).Select(l => new OpenPort(l.Port, Describe(l), "")).OrderBy(p => p.Port).ToList();
    }

    private static string Describe(Listener listener) => listener.Program.Length == 0 ? "" : listener.Services.Count == 0 || listener.Program.Equals("quibbon", StringComparison.OrdinalIgnoreCase) ? listener.Program : $"{listener.Program} ({string.Join(", ", listener.Services)})";

    public async Task<IReadOnlyList<Fact>> FactsAsync(CancellationToken cancellation)
    {
        var (accounts, ports) = (AccountsAsync(cancellation), PortsAsync(cancellation));
        await Task.WhenAll(accounts, ports);
        var facts = new List<Fact>();
        foreach (var account in (await accounts).Where(a => a.CanSignIn))
        {
            var subject = $"account:{account.Name}";
            facts.Add(new Fact(subject, $"{subject}/login", account.Id < 0 ? $"{account.Name} can sign in, from the domain" : $"The account {account.Name} (id {account.Id}) can sign in"));
            facts.AddRange(account.AdminBy.Select(by => new Fact(subject, $"{subject}/admin/{by}", $"{account.Name} is an administrator ({by})")));
            facts.AddRange(account.RemoteBy.Select(by => new Fact(subject, $"{subject}/remote/{by}", $"{account.Name} can sign in from other machines (group {by})")));
            facts.AddRange(account.Keys.DistinctBy(k => k.Fingerprint).Select(k => new Fact(subject, AccessReader.KeyFact(account.Name, k.Fingerprint), $"The SSH key {AccessReader.Describe(k)} opens {account.Name}")));
        }

        foreach (var port in await ports)
        {
            var subject = port.Port < WindowsWall.FirstPassingPort || port.Program.Length == 0 ? $"port:{port.Port}" : $"port:{port.Program}";
            facts.Add(new Fact(subject, subject, $"Port {port.Port} is open for other machines, {AccessReader.Describe(port)}"));
        }

        return facts;
    }
}

/// <summary>The same as <see cref="AccessProbe"/>, for Windows.</summary>
public sealed class WindowsAccessProbe(WindowsAccess access, SecurityWatch watch, IProcessRunner runner) : IProbe
{
    /// <summary>New, removed, enabled, disabled and unlocked accounts, new passwords set by somebody else, and changed groups.</summary>
    private const string AccountEvents = "EventID=4720 or EventID=4722 or EventID=4724 or EventID=4725 or EventID=4726 or EventID=4732 or EventID=4733 or EventID=4740 or EventID=4767";

    public string Name => AccessProbe.CheckName;
    public string Description => "The accounts that can sign in and their rights, the open ports with their programs, who is signed in now, the latest remote desktop logins, and the latest changes to accounts.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var fresh = (await watch.NewAsync(cancellation)).New;
        var text = new StringBuilder("New and not confirmed by anybody:\n");
        text.AppendLine(fresh.Count == 0 ? "nothing" : string.Join('\n', fresh.Select(f => $"- {f.Text}")));
        text.AppendLine("\nAccounts that can sign in:");
        foreach (var account in (await access.AccountsAsync(cancellation)).Where(a => a.CanSignIn))
            text.AppendLine(CultureInfo.InvariantCulture, $"- {account.Name}: {(account.AdminBy.Count > 0 ? $"administrator ({string.Join(", ", account.AdminBy)})" : "no administrator")}{string.Concat(account.RemoteBy.Select(r => $", group {r}"))}{string.Concat(account.Keys.Select(k => $", SSH key {AccessReader.Describe(k)}"))}");
        text.AppendLine("\nOpen ports that the firewall lets somebody reach:");
        foreach (var port in await access.PortsAsync(cancellation)) text.AppendLine(CultureInfo.InvariantCulture, $"- {port.Port}, {AccessReader.Describe(port)}");
        text.AppendLine("\nSigned in now:").AppendLine(await AskAsync("quser", [], cancellation));
        text.AppendLine("\nThe latest remote desktop logins:");
        try
        {
            var logins = await RemoteDesktop.ReadAsync(runner, TimeSpan.FromDays(7), cancellation);
            text.AppendLine(logins.Count == 0 ? "none in the last 7 days" : string.Join('\n', logins.OrderByDescending(l => l.At).Take(20).Select(l => string.Create(CultureInfo.InvariantCulture, $"- {l.At.UtcDateTime:yyyy-MM-dd HH:mm} UTC, {l.User} from {l.Address}"))));
        }
        catch (ProcessFailedException e)
        {
            text.AppendLine(e.Message);
        }

        text.AppendLine("\nThe latest changes to accounts:").AppendLine(Text.Truncate(await AskAsync("wevtutil", ["qe", "Security", $"/q:*[System[({AccountEvents}) and TimeCreated[timediff(@SystemTime) <= 259200000]]]", "/c:15", "/rd:true", "/f:text"], cancellation), 6000));
        return text.ToString();
    }

    private async Task<string> AskAsync(string program, string[] arguments, CancellationToken cancellation)
    {
        try
        {
            var result = await runner.RunAsync(program, arguments, TimeSpan.FromSeconds(20), cancellation);
            return result.Combined.Trim() is { Length: > 0 } text ? text : "nothing";
        }
        catch (ProcessFailedException e)
        {
            return e.Message;
        }
    }
}
