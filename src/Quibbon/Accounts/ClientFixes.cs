using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>
/// The only actions that people of clients may approve or decline, if an administrator lets them. Whatever is not in this list, such as a new action, is for the
/// team. Each of them is about one service that the settings of the server name, stays on this server, deletes nothing, and changes no settings.
/// </summary>
internal static class ClientFixes
{
    private const string Service = "service";

    /// <summary>With what each one does to those who use the service, for the person who decides.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Effects = new Dictionary<string, string>
    {
        ["start_service"] = "It is started. Nothing else on the server changes.",
        ["restart_service"] = "It is away for a moment while it starts again. Whoever uses it right then is interrupted.",
        ["reload_service"] = "The web server reads its configuration again. Visitors do not notice it.",
    };

    /// <summary>More than one thing depends on these: all containers, the network, or the way into the server.</summary>
    private static readonly HashSet<string> ForTeam = new(StringComparer.OrdinalIgnoreCase)
    {
        "ssh", "sshd", "docker", "com.docker.service", "containerd", "podman", "libvirtd", "quibbon", "quibbon-helper", "tailscaled", "wg-quick", "openvpn", "dbus", "dbus-broker", "polkit",
        "NetworkManager", "networking", "firewalld", "ufw", "nftables", "iptables", "netfilter-persistent", "crowdsec", "fail2ban", "TermService", "WinRM", "MpsSvc", "Dhcp", "Dnscache", "LanmanServer", "LanmanWorkstation",
    };

    private static readonly string[] OtherUnits = [".target", ".socket", ".timer", ".slice", ".scope", ".mount", ".automount", ".swap", ".path", ".device"];

    /// <returns>What it does, or null when the team decides.</returns>
    public static string? EffectOf(Proposal proposal) =>
        proposal.Arguments is { Count: 1 } arguments && arguments.TryGetValue(Service, out var service) && IsOneService(service) ? Effects.GetValueOrDefault(proposal.Action) : null;

    private static bool IsOneService(string service)
    {
        if (!ServiceNames.IsValid(service)) return false;
        if (ServiceNames.IsContainer(service)) return true;
        var name = service.EndsWith(".service", StringComparison.OrdinalIgnoreCase) && !ForTeam.Contains(service) ? service[..^".service".Length] : service;
        // Such as wg-quick@wg0.
        return !ForTeam.Contains(name.Split('@')[0]) && !name.StartsWith("systemd-", StringComparison.OrdinalIgnoreCase) && !OtherUnits.Any(u => name.EndsWith(u, StringComparison.OrdinalIgnoreCase));
    }
}
