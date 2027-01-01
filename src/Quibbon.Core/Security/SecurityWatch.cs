using System.Globalization;
using System.Text;
using System.Text.Json;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Watches;

namespace Quibbon.Security;

/// <summary>What was there when Quibbon first looked, and what a person has confirmed since. Everything else is new.</summary>
public sealed class KnownAccess(string path)
{
    private readonly Lock _lock = new();
    private HashSet<string>? _known;

    /// <returns>Those that nobody has confirmed. At the very first look, that is none.</returns>
    /// <exception cref="JsonException">The file is damaged. Starting again from here could hide something.</exception>
    public IReadOnlyList<Fact> NewOf(IReadOnlyList<Fact> facts)
    {
        lock (_lock)
        {
            if (_known is null && File.Exists(path)) _known = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(path));
            if (_known is null) Save([.. facts.Select(f => f.Id)]);
            return facts.Where(f => !_known!.Contains(f.Id)).ToList();
        }
    }

    public void Accept(IEnumerable<Fact> facts)
    {
        lock (_lock) Save([.. _known ?? [], .. facts.Select(f => f.Id)]);
    }

    /// <summary>If it comes back, it is new again.</summary>
    public void Forget(Func<string, bool> which)
    {
        lock (_lock)
            if (_known is not null) Save([.. _known.Where(k => !which(k))]);
    }

    private void Save(HashSet<string> known)
    {
        AtomicFile.Write(path, JsonSerializer.Serialize(known.Order(StringComparer.Ordinal)));
        _known = known;
    }
}

/// <summary>New ways into the server: accounts, administrators, SSH keys, sudo rules and open ports.</summary>
public sealed class SecurityWatch(Settings settings, IAccess reader, KnownAccess known, ServerChanges changes) : IWatch
{
    public const string Name = "security";

    /// <summary>Programs that open a port for a moment, such as a test, are nobody's problem.</summary>
    private const double PortMinutes = 2;

    public string Id => Name;
    public TimeSpan Every => reader.Every;

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var (all, fresh) = await NewAsync(cancellation);
        int Count(string kind, string part = "") => all.Count(f => f.Id.StartsWith(kind, StringComparison.Ordinal) && f.Id.Contains(part, StringComparison.Ordinal));
        return new WatchReading(
            fresh.GroupBy(f => f.Subject).Select(g => new Finding(g.Key, TitleOf(g.Key, [.. g]),
                $"This is new since Quibbon last knew this server:\n{string.Join('\n', g.Select(f => $"- {f.Text}"))}\nIt may be the work of an administrator, or of somebody who should not be here.", g.Key.StartsWith("port:", StringComparison.Ordinal) ? PortMinutes : 0)).ToList(),
            [$"Ways in: {Count("account:", "/login")} accounts, {all.Where(f => f.Id.Contains("/admin/", StringComparison.Ordinal)).DistinctBy(f => f.Subject).Count()} administrators, {Count("account:", "/key/")} SSH keys, {Count("port:")} open ports"]);
    }

    public async Task<(IReadOnlyList<Fact> All, IReadOnlyList<Fact> New)> NewAsync(CancellationToken cancellation)
    {
        // A port that Quibbon closed is no way in, although its program goes on.
        var facts = (await reader.FactsAsync(cancellation)).Where(f => !IsPort(f, settings.Monitor.Security.IgnorePorts) && !IsOwnPort(f) && !IsPort(f, changes.ClosedPorts)).ToList();
        return (facts, known.NewOf(facts));
    }

    /// <summary>The ports that an administrator gave Quibbon in the settings, also when systemd opened one for it. Another program there is still reported.
    /// One that only this server should reach is not among them: if others can, something is wrong.</summary>
    private bool IsOwnPort(Fact fact) => (fact.Text.EndsWith(", by the program quibbon", StringComparison.Ordinal) || fact.Text.EndsWith(", by the program quibbon, systemd", StringComparison.Ordinal)) && IsPort(fact, [settings.Port, .. settings.Entrances.Where(e => e.LocalPort is null).Select(e => e.Port)]);

    private static bool IsPort(Fact fact, IEnumerable<int> ports) => ports.Any(p => fact.Text.StartsWith($"Port {p} ", StringComparison.Ordinal));

    internal static string TitleOf(string subject, IReadOnlyList<Fact> facts)
    {
        var name = subject[(subject.IndexOf(':', StringComparison.Ordinal) + 1)..];
        if (subject.StartsWith("port:", StringComparison.Ordinal)) return int.TryParse(name, out _) ? $"Port {name} is open now" : $"The program {name} has opened a port";
        if (subject.StartsWith("sudo:", StringComparison.Ordinal)) return $"The sudo rules in {name} have changed";
        return facts.Any(f => f.Id.EndsWith("/login", StringComparison.Ordinal)) ? $"There is a new account {name}"
            : facts.Any(f => f.Id.Contains("/admin/", StringComparison.Ordinal)) ? $"{name} is an administrator now"
            : facts.Any(f => f.Id.Contains("/remote/", StringComparison.Ordinal)) ? $"{name} can sign in from other machines now" : $"There is a new SSH key for {name}";
    }
}

/// <summary>Who can come in, who is here, and what happened to accounts lately.</summary>
public sealed class AccessProbe(AccessReader reader, SecurityWatch watch, IProcessRunner runner) : IProbe
{
    public const string CheckName = "access";
    private static readonly string[] Programs = ["useradd", "usermod", "userdel", "groupadd", "gpasswd", "passwd", "chage", "sudo"];

    public string Name => CheckName;
    public string Description => "The accounts that can sign in, their SSH keys and rights, the open ports with their programs, who is signed in now, and the latest changes to accounts and uses of sudo.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var fresh = (await watch.NewAsync(cancellation)).New;
        var text = new StringBuilder("New and not confirmed by anybody:\n");
        text.AppendLine(fresh.Count == 0 ? "nothing" : string.Join('\n', fresh.Select(f => $"- {f.Text}")));
        text.AppendLine("\nAccounts that can sign in:");
        foreach (var account in reader.Accounts().Where(a => a.CanSignIn))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- {account.Name}: {(account.AdminBy.Count > 0 ? $"administrator ({string.Join(", ", account.AdminBy)})" : "no administrator")}, {(account.HasPassword ? "has a password" : "no password")}");
            foreach (var key in account.Keys) text.AppendLine(CultureInfo.InvariantCulture, $"  SSH key {AccessReader.Describe(key)}");
        }

        text.AppendLine("\nOpen ports:");
        foreach (var port in await reader.PortsAsync(cancellation)) text.AppendLine(CultureInfo.InvariantCulture, $"- {port.Port}, {AccessReader.Describe(port)}");
        var sessions = await reader.SessionsAsync(cancellation);
        text.AppendLine("\nSigned in now:").AppendLine(sessions.Count == 0 ? "nobody" : string.Join('\n', sessions.Select(s => $"- (session {s.Id}) {s.User} from {s.From}, since {s.Since}")));
        var journal = await runner.RunAsync("journalctl", ["--no-pager", "--output=short-iso", "--since=3 days ago", "--lines=40", .. Programs.Select(p => $"--identifier={p}")], TimeSpan.FromSeconds(20), cancellation);
        // For every command, sudo also writes that a session began and ended.
        text.AppendLine("\nThe latest changes to accounts and uses of sudo:").AppendLine(string.Join('\n', journal.Combined.Split('\n').Where(l => !l.Contains("pam_unix", StringComparison.Ordinal)).Select(l => Text.OneLine(l, 220))));
        return text.ToString();
    }
}
