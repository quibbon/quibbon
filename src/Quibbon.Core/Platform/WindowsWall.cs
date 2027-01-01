using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Quibbon.Platform;

/// <summary>Who gets through the firewall to a port.</summary>
public enum Reach
{
    Nobody,

    /// <summary>Only some addresses, such as those of the same network.</summary>
    Some,
    Everybody,
}

/// <summary>A program that waits for connections.</summary>
/// <param name="Program">Without <c>.exe</c>. Several services of Windows share one, so their names are with it.</param>
/// <param name="Path">Its file, <c>System</c> for Windows itself, or empty.</param>
public sealed record Listener(string Address, int Port, string Program, string Path, IReadOnlyList<string> Services);

/// <summary>One kind of network, and what Windows Firewall does there.</summary>
/// <param name="Name">As the rules call it: Domain, Private or Public.</param>
public sealed record WallProfile(string Name, bool IsActive, bool IsOn, bool LetsInByDefault);

/// <summary>Windows Firewall, with the rules of this server and those of the group policy, as they are in the registry. Asking Windows for them takes half a minute.</summary>
public sealed class WindowsWall(IReadOnlyList<WallProfile> profiles, IEnumerable<string> rules)
{
    private const string Own = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", OfPolicy = @"SOFTWARE\Policies\Microsoft\WindowsFirewall\FirewallRules";

    /// <summary>From here on, Windows gives ports to its own services, and other ones after each start.</summary>
    public const int FirstPassingPort = 49152;
    private static readonly (int Id, string Name)[] Networks = [(1, "Domain"), (2, "Private"), (4, "Public")];

    /// <summary>Rules for single users, for apps of the store, that ask who somebody is, or for a device nearby (TTK). They open nothing for strangers.</summary>
    private static readonly string[] Special = ["AppPkgId", "PFN", "LUAuth", "RUAuth", "RMauth", "Security", "TTK"];

    /// <summary>Only for some addresses of others, for one address of this server, such as the one of a VPN, or for one network card.</summary>
    private static readonly string[] Limits = ["RA4", "RA6", "LA4", "LA6", "IF"];

    private readonly List<Rule> _rules = [.. rules.Select(Parse).OfType<Rule>()];

    public IReadOnlyList<WallProfile> Profiles => profiles;

    /// <exception cref="ProcessFailedException">It cannot be read.</exception>
    public static WindowsWall Read()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var rules = new List<string>();
        foreach (var place in new[] { Own, OfPolicy })
            using (var key = Registry.LocalMachine.OpenSubKey(place))
                foreach (var name in key?.GetValueNames() ?? [])
                    if (key!.GetValue(name) is string rule) rules.Add(rule);
        return new WindowsWall(ReadProfiles(), rules);
    }

    /// <summary>What counts, also when a group policy says so.</summary>
    /// <exception cref="ProcessFailedException">It cannot be read.</exception>
    public static IReadOnlyList<WallProfile> ReadProfiles()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!;
            var policy = Activator.CreateInstance(type)!;
            object? Get(string name, params object[] of) => type.InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, policy, of, CultureInfo.InvariantCulture);
            var now = Convert.ToInt32(Get("CurrentProfileTypes"), CultureInfo.InvariantCulture);
            return [.. Networks.Select(n => new WallProfile(n.Name, (now & n.Id) != 0, Get("FirewallEnabled", n.Id) is true,
                Convert.ToInt32(Get("DefaultInboundAction", n.Id), CultureInfo.InvariantCulture) == 1 && Get("BlockAllInboundTraffic", n.Id) is not true))];
        }
        catch (Exception e) when (e is COMException or System.Reflection.TargetInvocationException or UnauthorizedAccessException or TypeLoadException)
        {
            throw new ProcessFailedException($"Windows Firewall cannot be read: {Text.OneLine((e.InnerException ?? e).Message, 200)}");
        }
    }

    /// <summary>In the networks that this server is in now.</summary>
    public Reach ReachOf(Listener listener) => profiles.Where(p => p.IsActive).Select(p => ReachIn(p, listener)).DefaultIfEmpty(Reach.Nobody).Max();

    private Reach ReachIn(WallProfile profile, Listener listener)
    {
        if (!profile.IsOn) return Reach.Everybody;
        var its = _rules.Where(r => r.IsAbout(profile.Name, listener)).ToList();
        if (its.Exists(r => r is { Allows: false, IsForSome: false })) return Reach.Nobody;
        if (profile.LetsInByDefault || its.Exists(r => r is { Allows: true, IsForSome: false })) return Reach.Everybody;
        return its.Exists(r => r.Allows) ? Reach.Some : Reach.Nobody;
    }

    /// <summary><c>v2.31|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|LPort=5357|RA4=LocalSubnet|App=System|Name=…|</c></summary>
    /// <returns>Null for a rule that says nothing about TCP connections from other machines.</returns>
    private static Rule? Parse(string text)
    {
        var fields = text.Split('|').Select(f => f.Split('=', 2)).Where(f => f.Length == 2).ToLookup(f => f[0], f => f[1], StringComparer.OrdinalIgnoreCase);
        string Of(string name) => fields[name].FirstOrDefault("");
        bool Is(string name, string value) => Of(name).Equals(value, StringComparison.OrdinalIgnoreCase);
        // Without a protocol, it is for all.
        if (!Is("Active", "TRUE") || !Is("Dir", "In") || Of("Protocol") is not ("" or "6") || fields.Any(f => Special.Any(s => f.Key.StartsWith(s, StringComparison.OrdinalIgnoreCase)))) return null;
        var ports = fields.Where(f => f.Key.StartsWith("LPort", StringComparison.OrdinalIgnoreCase)).SelectMany(f => f).ToList();
        return new Rule(!Is("Action", "Block"), [.. fields["Profile"]], ports, Environment.ExpandEnvironmentVariables(Of("App")), Of("Svc"),
            fields.Any(f => Limits.Any(l => f.Key.StartsWith(l, StringComparison.OrdinalIgnoreCase))));
    }

    private sealed record Rule(bool Allows, IReadOnlyList<string> Profiles, IReadOnlyList<string> Ports, string App, string Service, bool IsForSome)
    {
        public bool IsAbout(string profile, Listener listener) => (Profiles.Count == 0 || Profiles.Contains(profile, StringComparer.OrdinalIgnoreCase)) && (Ports.Count == 0 || Ports.Any(p => Has(p, listener.Port)))
            && (App.Length == 0 || IsProgram(listener)) && (Service is "" or "*" || listener.Services.Contains(Service, StringComparer.OrdinalIgnoreCase));

        /// <summary>Windows hides the path of its protected programs. Then the name has to do.</summary>
        private bool IsProgram(Listener listener) => listener.Path.Length > 0 ? App.Equals(listener.Path, StringComparison.OrdinalIgnoreCase) : listener.Program.Length > 0 && App.EndsWith($"\\{listener.Program}.exe", StringComparison.OrdinalIgnoreCase);

        private static bool Has(string ports, int port)
        {
            if (ports.Equals("RPC-EPMap", StringComparison.OrdinalIgnoreCase)) return port == 135;
            if (ports.Equals("RPC", StringComparison.OrdinalIgnoreCase)) return port >= FirstPassingPort;
            var ends = ports.Split('-');
            return int.TryParse(ends[0], CultureInfo.InvariantCulture, out var from) && int.TryParse(ends[^1], CultureInfo.InvariantCulture, out var to) && port >= from && port <= to;
        }
    }
}
