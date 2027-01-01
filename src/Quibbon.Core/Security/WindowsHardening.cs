using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Quibbon.Incidents;
using Quibbon.Platform;
using static Quibbon.Platform.WindowsShell;

namespace Quibbon.Security;

/// <summary>What the registry says about how this Windows is set up.</summary>
/// <param name="AsksFirst">Remote desktop wants the password before it shows anything (NLA).</param>
/// <param name="LocksAfter">Wrong passwords until an account is locked. 0: never.</param>
/// <param name="Edition">Such as <c>ServerStandard</c> or <c>Professional</c>.</param>
public sealed record WindowsSetup(int RemoteDesktopPort, bool AsksFirst, int LocksAfter, bool IsServer, int Build, string Edition, bool UpdatesAreOff)
{
    /// <exception cref="ProcessFailedException">It cannot be read.</exception>
    public static WindowsSetup Read()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        const string Policies = @"SOFTWARE\Policies\Microsoft\", Station = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", Version = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        static object? Of(string place, string name)
        {
            using var key = Registry.LocalMachine.OpenSubKey(place);
            return key?.GetValue(name);
        }

        // A group policy wins.
        var asks = Of(Policies + @"Windows NT\Terminal Services", "UserAuthentication") ?? Of(Station, "UserAuthentication");
        var threshold = WindowsLockout.Threshold() ?? throw new ProcessFailedException("The rules for wrong passwords cannot be read.");
        return new WindowsSetup(Of(Station, "PortNumber") as int? ?? 3389, asks is 1, threshold, (Of(Version, "InstallationType") as string ?? "").StartsWith("Server", StringComparison.Ordinal),
            int.TryParse(Of(Version, "CurrentBuildNumber") as string, CultureInfo.InvariantCulture, out var build) ? build : 0, Of(Version, "EditionID") as string ?? "",
            Of(Policies + @"Windows\WindowsUpdate\AU", "NoAutoUpdate") is 1 || Of(@"SYSTEM\CurrentControlSet\Services\wuauserv", "Start") is 4);
    }
}

internal static partial class WindowsLockout
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rules
    {
        public uint Duration;
        public uint Window;
        public uint Threshold;
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetUserModalsGet(string? server, int level, out nint buffer);

    [LibraryImport("netapi32.dll")]
    private static partial int NetApiBufferFree(nint buffer);

    /// <returns>Null when Windows does not say.</returns>
    public static int? Threshold()
    {
        if (NetUserModalsGet(null, 3, out var buffer) != 0) return null;
        try
        {
            return (int)Marshal.PtrToStructure<Rules>(buffer).Threshold;
        }
        finally
        {
            _ = NetApiBufferFree(buffer);
        }
    }
}

/// <summary>The same as <see cref="HardeningChecks"/>, for Windows. It only reads.</summary>
/// <param name="setup">For tests.</param>
/// <param name="wall">For tests.</param>
public sealed class WindowsHardeningChecks(WindowsShell shell, WindowsAccess access, ServerChanges changes, Settings settings, TimeProvider clock, Func<WindowsSetup>? setup = null, Func<WindowsWall>? wall = null) : IHardeningChecks
{
    private const string Desktop = "remote desktop", Firewall = "firewall", Ports = "open ports", Accounts = "accounts", Virus = "virus protection", Sharing = "file sharing", Updates = "updates";

    /// <summary>The group of rules for remote desktop, by an id that is the same in every language.</summary>
    private const string DesktopRules = "'@FirewallAPI.dll,-28752'";
    private const int GuestId = 501, OldSignatureDays = 7, SoonDays = 90;
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(60);

    private static readonly Dictionary<int, (string Name, HardeningLevel Level)> OnlyOnWindows = new()
    {
        [135] = ("the directory of Windows services (RPC)", HardeningLevel.Important), [5985] = ("the remote control of Windows (WinRM)", HardeningLevel.Important), [5986] = ("the remote control of Windows (WinRM)", HardeningLevel.Important),
        [1434] = ("the administrator connection of SQL Server", HardeningLevel.Important),
    };

    /// <summary>The last day with security updates that everybody gets, from Microsoft's pages about the life cycle. Windows itself does not know it. Large companies get them for longer on a PC.</summary>
    private static readonly (bool IsServer, int Build, string Name, DateOnly End, DateOnly EndForCompanies)[] Versions =
    [
        (true, 9600, "Windows Server 2012 R2", new(2023, 10, 10), new(2023, 10, 10)), (true, 14393, "Windows Server 2016", new(2027, 1, 12), new(2027, 1, 12)), (true, 17763, "Windows Server 2019", new(2029, 1, 9), new(2029, 1, 9)),
        (true, 20348, "Windows Server 2022", new(2031, 10, 14), new(2031, 10, 14)), (true, 25398, "Windows Server 23H2", new(2025, 10, 24), new(2025, 10, 24)), (true, 26100, "Windows Server 2025", new(2034, 10, 10), new(2034, 10, 10)),
        (false, 19045, "Windows 10 22H2", new(2025, 10, 14), new(2025, 10, 14)), (false, 22621, "Windows 11 22H2", new(2024, 10, 8), new(2025, 10, 14)), (false, 22631, "Windows 11 23H2", new(2025, 11, 11), new(2026, 11, 10)),
        (false, 26100, "Windows 11 24H2", new(2026, 10, 13), new(2027, 10, 12)), (false, 26200, "Windows 11 25H2", new(2027, 10, 12), new(2028, 10, 10)),
    ];

    public Task<HardeningReport> RunAsync(HardeningReport? before, CancellationToken cancellation) => HardeningChecks.RunAreasAsync(
        [(Desktop, DesktopAsync), (Firewall, _ => Task.FromResult(FirewallItems())), (Ports, PortsAsync), (Accounts, AccountsAsync), (Virus, VirusAsync), (Sharing, SharingAsync), (Updates, _ => Task.FromResult(UpdateItems()))], before, clock, cancellation);

    private WindowsSetup Setup => (setup ?? WindowsSetup.Read)();
    private WindowsWall Wall => (wall ?? WindowsWall.Read)();

    private async Task<List<OpenPort>> PublicPortsAsync(CancellationToken cancellation) =>
        (await access.PortsAsync(cancellation, onlyPublic: true)).Where(p => !settings.Monitor.Security.IgnorePorts.Contains(p.Port) && !changes.ClosedPorts.Contains(p.Port)).ToList();

    private async Task<IEnumerable<HardeningItem>> DesktopAsync(CancellationToken cancellation)
    {
        var now = Setup;
        if (!(await PublicPortsAsync(cancellation)).Any(p => p.Port == now.RemoteDesktopPort)) return [];
        var items = new List<HardeningItem>
        {
            new("rdp-open", now.RemoteDesktopPort.ToString(CultureInfo.InvariantCulture), Desktop, HardeningLevel.Important, "Remote desktop is open for everybody",
                $"Programs guess passwords at port {now.RemoteDesktopPort} of every public server, all day long, and a hole in remote desktop itself would let a stranger in. Quibbon cannot see a firewall of your hosting company. If only you get through that one, mark this as intended.")
            {
                Steps =
                [
                    new ManualStep("Find out from which addresses you connect, or use a VPN such as Tailscale. Keep your window open until the end: whoever has another address is locked out.", ""),
                    new ManualStep("Let in only those addresses. Put yours in place of 203.0.113.10.", $"Set-NetFirewallRule -Group {DesktopRules} -RemoteAddress 203.0.113.10"),
                    new ManualStep("Try in a new window whether you can still connect. This lets everybody in again:", $"Set-NetFirewallRule -Group {DesktopRules} -RemoteAddress Any"),
                ],
            },
        };
        if (!now.AsksFirst)
            items.Add(new HardeningItem("rdp-no-nla", "off", Desktop, HardeningLevel.Urgent, "Remote desktop shows its sign-in page to everybody", "It does not ask for the password first (Network Level Authentication). The worst holes in remote desktop so far could only be used that way.")
            {
                Steps = [new ManualStep("Switch it on.", @"Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' UserAuthentication 1")],
            });
        return items;
    }

    private IEnumerable<HardeningItem> FirewallItems()
    {
        var active = Wall.Profiles.Where(p => p.IsActive).ToList();
        string Named(IEnumerable<WallProfile> some) => string.Join(" and ", some.Select(p => p.Name.ToLowerInvariant()));
        if (active.Where(p => !p.IsOn).ToList() is { Count: > 0 } off)
            return [new HardeningItem("firewall", $"off: {Named(off)}", Firewall, HardeningLevel.Important, "Windows Firewall is switched off",
                $"This is so for {Named(off)} networks, and this server is in one now. Every program that opens a port can be reached at once, and Quibbon cannot block attackers.")
            {
                Steps = [new ManualStep("Make sure that it lets in what you need, remote desktop most of all. Otherwise you lock yourself out.", $"Enable-NetFirewallRule -Group {DesktopRules}"), new ManualStep("Switch it on.", "Set-NetFirewallProfile -All -Enabled True")],
            }];
        return active.Where(p => p.LetsInByDefault).ToList() is not { Count: > 0 } open ? [] : [new HardeningItem("firewall-lets-in", Named(open), Firewall, HardeningLevel.Important, "Windows Firewall lets everything in",
            $"For {Named(open)} networks, it only stops what a rule forbids. Usually it stops everything that no rule allows.")
        {
            Steps = [new ManualStep("Make sure that there are rules for what you need, remote desktop most of all. Otherwise you lock yourself out.", $"Enable-NetFirewallRule -Group {DesktopRules}"), new ManualStep("Let in only what a rule allows.", "Set-NetFirewallProfile -All -DefaultInboundAction Block")],
        }];
    }

    private async Task<IEnumerable<HardeningItem>> PortsAsync(CancellationToken cancellation)
    {
        var desktop = Setup.RemoteDesktopPort;
        var items = new List<HardeningItem>();
        foreach (var port in (await PublicPortsAsync(cancellation)).Where(p => p.Port != desktop))
        {
            // A second SQL Server has a port of its own each time.
            var isSql = port.Program.StartsWith("sqlservr", StringComparison.OrdinalIgnoreCase);
            if (!OnlyOnWindows.TryGetValue(port.Port, out var known) && !HardeningChecks.NotForStrangers.TryGetValue(port.Port, out known) && !isSql) continue;
            var (what, level) = isSql ? ("SQL Server", HardeningLevel.Important) : known;
            items.Add(new HardeningItem($"port-{port.Port}", AccessReader.Describe(port), Ports, level, $"Port {port.Port} is open for everybody",
                $"It is usually {what}, and here it is opened {AccessReader.Describe(port)}. Strangers should not reach it. Quibbon cannot see a firewall of your hosting company.")
            {
                Steps =
                [
                    new ManualStep("See which rules of the firewall let others in.", $"Get-NetFirewallPortFilter -Protocol TCP | Where-Object LocalPort -eq {port.Port} | Get-NetFirewallRule | Where-Object {{ $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' }}"),
                    new ManualStep("Limit each of them to the addresses that need it, or switch it off.", "Set-NetFirewallRule -Name <name> -RemoteAddress <address>"),
                ],
            });
        }

        return items;
    }

    private async Task<IEnumerable<HardeningItem>> AccountsAsync(CancellationToken cancellation)
    {
        var (now, items) = (Setup, new List<HardeningItem>());
        if (now.LocksAfter == 0)
        {
            // Somebody has to reach a sign-in before it matters much.
            var isOpen = (await PublicPortsAsync(cancellation)).Any(p => p.Port == now.RemoteDesktopPort || p.Port is 445 or 5985 or 5986);
            items.Add(new HardeningItem("no-lockout", isOpen ? "never, open" : "never", Accounts, isOpen ? HardeningLevel.Important : HardeningLevel.Tip, "Wrong passwords never lock an account", "A program may try as many passwords as it likes. Windows can lock an account for some minutes after several wrong ones.")
            {
                Steps = [new ManualStep("Lock an account for 10 minutes after 10 wrong passwords. Somebody who keeps guessing can then keep the owner of that account out too, so let in only your own addresses as well. In a domain, set this in the group policy.", "net accounts /lockoutthreshold:10 /lockoutduration:10 /lockoutwindow:10")],
            });
        }

        if ((await access.AccountsAsync(cancellation)).FirstOrDefault(a => a.Id == GuestId && a.CanSignIn) is { } guest)
            items.Add(new HardeningItem("guest-account", "on", Accounts, HardeningLevel.Important, $"The account {guest.Name} is switched on", "It is meant for everybody and needs no password. Windows has it switched off.") { Steps = [new ManualStep("Switch it off.", "Get-LocalUser | Where-Object { $_.SID -like '*-501' } | Disable-LocalUser")] });
        return items;
    }

    private async Task<IEnumerable<HardeningItem>> VirusAsync(CancellationToken cancellation)
    {
        // Somebody who installs another program often removes Defender, and then there is no such service.
        var answer = await shell.AskAsync("""
            $service = Get-Service WinDefend -ErrorAction SilentlyContinue
            if (-not $service -or "$($service.Status)" -ne 'Running') { @{ on = $false } } else { $now = Get-MpComputerStatus; @{ on = [bool]($now.AntivirusEnabled -and $now.RealTimeProtectionEnabled); mode = "$($now.AMRunningMode)"; age = [int64]$now.AntivirusSignatureAge } }
            """, Slow, cancellation);
        // Passive: it leaves the work to another program.
        if (TextOf(answer, "mode").Contains("Passive", StringComparison.OrdinalIgnoreCase)) return [];
        if (TextOf(answer, "on") != "true")
            return [new HardeningItem("no-virus-protection", "off", Virus, HardeningLevel.Important, "Microsoft Defender does not protect this server", "It is switched off or removed, which is also what many intruders do first. If another program protects this server, mark this as intended.")
            {
                Steps = [new ManualStep("On Windows Server, install it if it is missing. This needs a reboot.", "Install-WindowsFeature Windows-Defender"), new ManualStep("Switch the protection on.", "Set-MpPreference -DisableRealtimeMonitoring $false")],
            }];
        return NumberOf(answer, "age") is not (> OldSignatureDays and var age) ? [] : [new HardeningItem("old-virus-protection", "old", Virus, HardeningLevel.Important, "Microsoft Defender does not know new viruses", $"It got its last signatures more than {OldSignatureDays} days ago{(age < 3650 ? $", {age} days" : "")}. Usually they come several times a day.")
        {
            Steps = [new ManualStep("Get them now. If this fails, its message tells why.", "Update-MpSignature")],
        }];
    }

    private async Task<IEnumerable<HardeningItem>> SharingAsync(CancellationToken cancellation) =>
        TextOf(await shell.AskAsync("@{ old = $(if ((Get-Service LanmanServer -ErrorAction SilentlyContinue).Status -eq 'Running') { [bool](Get-SmbServerConfiguration).EnableSMB1Protocol } else { $false }) }", Slow, cancellation), "old") != "true" ? []
            : [new HardeningItem("smb1", "on", Sharing, HardeningLevel.Important, "The old file sharing SMB 1 is switched on", "It is the one through which WannaCry spread. Only very old devices, such as some scanners, still need it.")
            {
                Steps = [new ManualStep("See whether somebody still uses it: switch on its log, and look some days later under Applications and Services Logs, Microsoft, Windows, SMBServer, Audit.", "Set-SmbServerConfiguration -AuditSmb1Access $true -Force"), new ManualStep("Switch it off.", "Set-SmbServerConfiguration -EnableSMB1Protocol $false -Force")],
            }];

    private IEnumerable<HardeningItem> UpdateItems()
    {
        var (now, today, items) = (Setup, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), new List<HardeningItem>());
        // One that is long gone is not in the list, and one that is newer than Quibbon neither.
        var mine = Versions.Where(v => v.IsServer == now.IsServer).ToList();
        if (now.Build > 0 && mine.OrderBy(v => v.Build).FirstOrDefault(v => v.Build == now.Build || now.Build < mine.Min(m => m.Build)) is { Name: not null } version)
        {
            var isCompany = now.Edition.StartsWith("Enterprise", StringComparison.OrdinalIgnoreCase) || now.Edition.StartsWith("Education", StringComparison.OrdinalIgnoreCase);
            var (end, name) = (isCompany ? version.EndForCompanies : version.End, version.Build == now.Build ? version.Name : string.Create(CultureInfo.InvariantCulture, $"This version of Windows, build {now.Build},"));
            // Some editions for devices, and servers whose owner pays, get them for longer.
            const string Paid = "If you pay for longer support, mark this as intended.", Move = "Make a backup, and then move to a newer version of Windows. Often it is safer to set up a new server and move over.";
            if (!now.Edition.Contains("LTSC", StringComparison.OrdinalIgnoreCase) && !now.Edition.EndsWith('S') && end.AddDays(-SoonDays) < today)
                items.Add(end < today
                    ? new HardeningItem("system-too-old", name, Updates, HardeningLevel.Urgent, $"{name.TrimEnd(',')} gets no more security updates", string.Create(CultureInfo.InvariantCulture, $"The usual support ended {(version.Build == now.Build ? "on" : "before")} {end:yyyy-MM-dd}. New holes stay open since then. {Paid}")) { Steps = [new ManualStep(Move, "")] }
                    : new HardeningItem("system-soon-too-old", name, Updates, HardeningLevel.Important, string.Create(CultureInfo.InvariantCulture, $"{name} gets security updates only until {end:yyyy-MM-dd}"), $"After that day, new holes stay open. {Paid}") { Steps = [new ManualStep(Move, "")] });
        }

        if (now.UpdatesAreOff)
            items.Add(new HardeningItem("updates-by-hand", "off", Updates, HardeningLevel.Tip, "Windows does not look for updates by itself", "Somebody switched that off. Quibbon tells you when a security update waits for some days, and can install it when you approve.") { Steps = [new ManualStep("On Windows Server, this opens a menu in which you choose how updates are installed.", "sconfig")] });
        return items;
    }
}
