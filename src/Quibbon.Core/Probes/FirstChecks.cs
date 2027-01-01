using Quibbon.Incidents;
using Quibbon.Kits;
using Quibbon.Platform;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Probes;

/// <summary>
/// The checks that obviously belong to a problem. Code runs them before the LLM is asked anything, so it starts from the right
/// evidence. That saves steps with every model, and small local ones often do not find the way there by themselves.
/// </summary>
/// <param name="instead">On a hub, which knows nothing of the settings of its servers: the checks for a problem.</param>
public sealed class FirstChecks(Settings settings, Func<string, IReadOnlyList<(string Check, Dictionary<string, string> Arguments)>>? instead = null)
{
    /// <summary>Problems that come with time or from outside, not from a change on the server.</summary>
    private static readonly string[] NotFromChanges = ["attack", "watch:security", "watch:hardening", "watch:updates", "watch:reboot", "watch:restore", "watch:certificate", "watch:disk-health", IncidentDesk.NewerImage];

    public IReadOnlyList<(string Check, Dictionary<string, string> Arguments)> For(string ruleKey) =>
        instead is not null ? instead(ruleKey) : settings.Monitor.Changes.Enabled && !NotFromChanges.Any(k => ruleKey.StartsWith(k, StringComparison.Ordinal)) ? [.. Of(ruleKey), (RecentChangesProbe.CheckName, [])] : Of(ruleKey);

    private IReadOnlyList<(string Check, Dictionary<string, string> Arguments)> Of(string ruleKey)
    {
        var parts = ruleKey.Split(':', 2);
        var name = parts.Length > 1 ? parts[1] : "";
        return parts[0] switch
        {
            "service" => [Service(name)],
            "website-down" or "website-slow" when settings.Monitor.Websites.Find(w => w.Name == name) is { } site =>
            [
                .. site.Log.Length > 0 ? [("read_log", new Dictionary<string, string> { ["log"] = site.Log, ["lines"] = "40" })] : Array.Empty<(string, Dictionary<string, string>)>(),
                .. site.Service.Length > 0 ? [Service(site.Service)] : Array.Empty<(string, Dictionary<string, string>)>(),
            ],
            // The addresses of a network, or what else happened around a login.
            "attack" when name.Contains('/', StringComparison.Ordinal) || name.StartsWith("login:", StringComparison.Ordinal) => [("failed_logins", [])],
            "cpu" or "memory" => [("processes", [])],
            "disk" or "disk-soon" => settings.Diagnostics.Directories.Where(d => IsOn(d.Path, name)).Select(d => ("directory_sizes", new Dictionary<string, string> { ["directory"] = d.Name })).ToList(),
            "watch" => ForWatch(name),
            _ => [],
        };
    }

    private List<(string, Dictionary<string, string>)> ForWatch(string id)
    {
        var parts = id.Split(':');
        return parts[0] switch
        {
            "failed" => [("failed_unit", new() { ["unit"] = id["failed:".Length..] })],
            // What the log of the errors says about it, and the web server itself.
            "web-errors" => [("read_log", new() { ["log"] = ErrorLogOf(id["web-errors:".Length..]), ["lines"] = "60" }), .. settings.Monitor.Websites.Where(w => w.Log == parts[^1] && w.Service.Length > 0).Take(1).Select(w => Service(w.Service))],
            SqlServerWatch.Name when parts.Length > 1 => [(SqlServerProbe.CheckName, new() { ["instance"] = parts[1] }), Service(SqlServer.ServiceOf(parts[1]))],
            IisWatch.Name => [(IisProbe.CheckName, [])],
            SecurityWatch.Name => [(AccessProbe.CheckName, [])],
            "containers" when parts.Length > 1 => [Service(ServiceNames.OfContainer(parts[1])), ("container_usage", [])],
            "kit" when parts.Length > 1 && settings.AllKitPlaces().FirstOrDefault(p => p.Name == parts[1]) is { } place =>
                KitParts.ChecksFor(place).Select(c => (c, new Dictionary<string, string> { [KitParts.On] = place.Name })).ToList(),
            _ => [],
        };
    }

    /// <summary><c>nginx-error</c> for <c>nginx-access</c>, if there is one.</summary>
    private string ErrorLogOf(string log) => settings.Diagnostics.Logs.Find(l => l.Name != log && l.Name == log.Replace("access", "error", StringComparison.Ordinal))?.Name ?? log;

    public IEnumerable<(string Check, Dictionary<string, string> Arguments)> ForRoutine(string kind) => Routine.Checks(kind, settings);

    private static (string, Dictionary<string, string>) Service(string name) => ("service", new() { ["service"] = name });

    private static bool IsOn(string path, string disk) => Path.GetFullPath(path).StartsWith(disk, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
