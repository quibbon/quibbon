using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Quibbon.Platform;

namespace Quibbon.Security;

/// <param name="Blob">The public key itself, in base64.</param>
/// <param name="Fingerprint">As <c>ssh-keygen -l</c> shows it.</param>
public sealed record SshKey(string File, string Blob, string Fingerprint, string Comment);

/// <param name="Expires">The day from which nobody can sign in with it, counted from 1970, or empty.</param>
/// <param name="AdminBy">What gives it full rights, or nothing.</param>
/// <param name="Keys">The SSH keys that open it.</param>
public sealed record UserAccount(string Name, int Id, string Expires, bool HasShell, bool IsExpired, bool HasPassword, IReadOnlyList<string> AdminBy, IReadOnlyList<SshKey> Keys)
{
    /// <summary>On Windows, the groups that let it in from other machines.</summary>
    public IReadOnlyList<string> RemoteBy { get; init; } = [];

    public bool CanSignIn => HasShell && !IsExpired;

    /// <summary>Somebody can come in with it and repair the server.</summary>
    public bool IsWayIn => CanSignIn && AdminBy.Count > 0 && (HasPassword || Keys.Count > 0);
}

/// <param name="Container">The container behind it, or empty.</param>
public sealed record OpenPort(int Port, string Program, string Container);

public sealed record LoginSession(string Id, string User, string From, string Since);

/// <summary>One thing that lets somebody in, or gives more rights.</summary>
/// <param name="Subject">What it belongs to, such as <c>account:bob</c> or <c>port:8080</c>.</param>
/// <param name="Id">Tells it from everything else, also after a restart.</param>
public sealed record Fact(string Subject, string Id, string Text);

/// <summary>Reads who can come into this server, and through which ports.</summary>
public interface IAccess
{
    /// <summary>How often to look.</summary>
    TimeSpan Every { get; }

    /// <summary>Everything that would matter if a stranger had added it.</summary>
    /// <exception cref="ProcessFailedException">Something cannot be read.</exception>
    Task<IReadOnlyList<Fact>> FactsAsync(CancellationToken cancellation);

    Task<IReadOnlyList<UserAccount>> AccountsAsync(CancellationToken cancellation);

    /// <summary>TCP ports that other machines can reach.</summary>
    /// <param name="onlyPublic">Without those at a private address, such as the one of a VPN.</param>
    /// <exception cref="ProcessFailedException">They cannot be read.</exception>
    Task<IReadOnlyList<OpenPort>> PortsAsync(CancellationToken cancellation, bool onlyPublic = false);
}

/// <summary>Reads who can come into this Linux server, and through which ports.</summary>
/// <param name="root">Where <c>/etc</c> is, for tests.</param>
public sealed partial class AccessReader(IProcessRunner runner, DockerClient docker, TimeProvider clock, string root = "") : IAccess
{
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public Task<IReadOnlyList<UserAccount>> AccountsAsync(CancellationToken cancellation) => Task.FromResult(Accounts());

    /// <summary>From here on, programs that do not care get a port, and another one at every start.</summary>
    private const int FirstPassingPort = 32768;
    private const int MaxFile = 1 << 20;
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(15);
    private static readonly string[] NoShells = ["nologin", "false", "sync", "shutdown", "halt"];

    /// <summary>The groups whose members can do everything. Whoever may use Docker can too.</summary>
    private static readonly string[] AdminGroups = ["sudo", "wheel", "admin", "docker"];

    /// <exception cref="IOException">A file cannot be read.</exception>
    public IReadOnlyList<UserAccount> Accounts()
    {
        var shadow = Table("shadow").Where(f => f.Length > 7).DistinctBy(f => f[0]).ToDictionary(f => f[0]);
        var groups = Table("group").Where(f => f.Length > 3 && AdminGroups.Contains(f[0])).ToList();
        var rules = SudoFiles().SelectMany(f => Read(f).Split('\n')).ToList();
        var today = clock.GetUtcNow().ToUnixTimeSeconds() / 86400;
        var accounts = new List<UserAccount>();
        foreach (var user in Table("passwd").Where(f => f.Length > 6))
        {
            var (name, id) = (user[0], int.TryParse(user[2], CultureInfo.InvariantCulture, out var number) ? number : -1);
            var secret = shadow.GetValueOrDefault(name);
            var adminBy = new List<string>();
            if (id == 0) adminBy.Add("id 0");
            adminBy.AddRange(groups.Where(g => g[2] == user[3] || g[3].Split(',').Contains(name)).Select(g => $"group {g[0]}"));
            if (id != 0 && rules.Any(r => r.StartsWith(name, StringComparison.Ordinal) && r.Length > name.Length && char.IsWhiteSpace(r[name.Length]))) adminBy.Add("sudo rules");
            var expires = secret?[7] ?? "";
            accounts.Add(new UserAccount(name, id, expires, !NoShells.Contains(user[6].Split('/')[^1]), long.TryParse(expires, CultureInfo.InvariantCulture, out var day) && day <= today,
                secret is not null && secret[1].Length > 0 && secret[1][0] is not ('!' or '*'), adminBy, Keys(user[5])));
        }

        return accounts;
    }

    /// <summary>How the password of each account that can sign in is stored. It must not leave this process.</summary>
    /// <exception cref="IOException">A file cannot be read.</exception>
    internal IReadOnlyList<(string Account, string Secret)> Secrets()
    {
        var able = Accounts().Where(a => a.CanSignIn).Select(a => a.Name).ToHashSet();
        return Table("shadow").Where(f => f.Length > 7 && able.Contains(f[0])).Select(f => (f[0], f[1])).ToList();
    }

    private IReadOnlyList<SshKey> Keys(string home)
    {
        if (!home.StartsWith('/') || home == "/") return [];
        var keys = new List<SshKey>();
        foreach (var name in new[] { "authorized_keys", "authorized_keys2" })
        {
            var file = $"{home}/.ssh/{name}";
            keys.AddRange(KeysIn(root + file).Select(k => k with { File = file }));
        }

        return keys;
    }

    /// <summary>The user of the account owns this file, so it may be anything. Only what looks like a key is used of it.</summary>
    internal static IEnumerable<SshKey> KeysIn(string file)
    {
        var info = new FileInfo(file);
        return !info.Exists || (info.ResolveLinkTarget(returnFinalTarget: true) ?? info) is not FileInfo { Exists: true } target || target.Length > MaxFile || !IsPlain(target) ? [] : ParseKeys(File.ReadAllText(target.FullName), file);
    }

    /// <summary>A pipe would never end.</summary>
    private static bool IsPlain(FileInfo file) => (file.Attributes & (FileAttributes.Device | FileAttributes.Directory)) == 0 && file.Length > 0;

    internal static IEnumerable<SshKey> ParseKeys(string text, string file)
    {
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            if (KeyLine().Match(line) is not { Success: true } match) continue;
            var blob = match.Groups["blob"].Value;
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(blob);
            }
            catch (FormatException)
            {
                continue;
            }

            yield return new SshKey(file, blob, $"SHA256:{Convert.ToBase64String(SHA256.HashData(bytes)).TrimEnd('=')}", Text.OneLine(match.Groups["comment"].Value.Trim(), 80));
        }
    }

    [GeneratedRegex("""(^|\s)(ssh-[a-z0-9-]+|ecdsa-sha2-[a-z0-9-]+|sk-[a-z0-9@.-]+)\s+(?<blob>AAAA[A-Za-z0-9+/]+={0,2})(?<comment>.*)$""")]
    private static partial Regex KeyLine();

    /// <summary>TCP ports that other machines can reach, unless a firewall is in between.</summary>
    /// <exception cref="ProcessFailedException">They cannot be read.</exception>
    /// <param name="onlyPublic">Without those at a private address, such as the one of a VPN.</param>
    public async Task<IReadOnlyList<OpenPort>> PortsAsync(CancellationToken cancellation, bool onlyPublic = false)
    {
        var listening = await runner.RunAsync("ss", ["-H", "-l", "-t", "-n", "-p"], Quick, cancellation);
        if (listening.ExitCode != 0) throw new ProcessFailedException($"The open ports cannot be read: {listening.Combined}");
        var published = new List<OpenPort>();
        // A server without Docker has no socket. If Docker only does not answer, its ports are not known, and nothing is.
        if (File.Exists("/var/run/docker.sock"))
            foreach (var container in await docker.ListAsync(cancellation))
                foreach (var port in container?["Ports"]?.AsArray() ?? [])
                    if (port?["PublicPort"]?.GetValue<int>() is { } number && port["Type"]?.ToString() == "tcp" && (port["IP"]?.ToString() ?? "") is var at && !IsLocal(at) && !(onlyPublic && IsPrivate(at)))
                        published.Add(new OpenPort(number, "Docker", container?["Names"]?[0]?.ToString().TrimStart('/') ?? ""));
        return published.Concat(ParsePorts(listening.Output, onlyPublic).Where(p => published.All(d => d.Port != p.Port))).DistinctBy(p => p.Port).OrderBy(p => p.Port).ToList();
    }

    internal static IEnumerable<OpenPort> ParsePorts(string output, bool onlyPublic = false)
    {
        foreach (var line in output.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[3].LastIndexOf(':') is not (> 0 and var colon) || IsLocal(fields[3][..colon]) || (onlyPublic && IsPrivate(fields[3][..colon])) || !int.TryParse(fields[3].AsSpan(colon + 1), CultureInfo.InvariantCulture, out var port)) continue;
            yield return new OpenPort(port, string.Join(", ", ProgramsIn(line)), "");
        }
    }

    /// <summary>The programs that listen at this port, also those that only this server itself can reach.</summary>
    public static IEnumerable<string> ProgramsAt(int port, string output) =>
        output.Split('\n').Where(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 3 } fields && fields[3].EndsWith($":{port}", StringComparison.Ordinal)).SelectMany(ProgramsIn).Distinct();

    private static IEnumerable<string> ProgramsIn(string line) => ProgramName().Matches(line).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);

    [GeneratedRegex("""\("([^"]+)",pid=""")]
    private static partial Regex ProgramName();

    private static bool IsLocal(string address) => address.TrimStart('[') is var plain && (plain.StartsWith("127.", StringComparison.Ordinal) || plain.StartsWith("::1", StringComparison.Ordinal) || plain.StartsWith("::ffff:127.", StringComparison.Ordinal));

    /// <summary>One single address that nobody on the internet can reach. "All addresses" is not one.</summary>
    internal static bool IsPrivate(string address) => System.Net.IPAddress.TryParse(address.Trim('[', ']').Split('%')[0], out var one) && !one.Equals(System.Net.IPAddress.Any) && !one.Equals(System.Net.IPAddress.IPv6Any) && Actions.NeverBlock.IsPrivate(one.IsIPv4MappedToIPv6 ? one.MapToIPv4() : one);

    /// <exception cref="ProcessFailedException">They cannot be read.</exception>
    public async Task<IReadOnlyList<LoginSession>> SessionsAsync(CancellationToken cancellation)
    {
        if (!Directory.Exists("/run/systemd/system") && root.Length == 0) return [];
        var list = await runner.RunAsync("loginctl", ["list-sessions", "--no-legend", "--no-pager"], Quick, cancellation);
        var ids = list.Output.Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault("")).Where(i => i.Length > 0).ToList();
        if (list.ExitCode != 0 || ids.Count == 0) return [];
        var shown = await runner.RunAsync("loginctl", ["show-session", "--property=Id", "--property=Name", "--property=RemoteHost", "--property=TTY", "--property=Service", "--property=Timestamp", "--property=Class", "--property=State", "--", .. ids], Quick, cancellation);
        var sessions = new List<LoginSession>();
        foreach (var block in shown.Output.ReplaceLineEndings("\n").Split("\n\n"))
        {
            var values = block.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2).DistinctBy(p => p[0]).ToDictionary(p => p[0], p => p[1]);
            string Of(string key) => values.GetValueOrDefault(key, "");
            // Others belong to systemd itself.
            if (!Of("Class").StartsWith("user", StringComparison.Ordinal) || Of("State") == "closing" || Of("Id").Length == 0) continue;
            sessions.Add(new LoginSession(Of("Id"), Of("Name"), Of("RemoteHost") is { Length: > 0 } host ? host : $"this server{(Of("TTY").Length > 0 ? $", {Of("TTY")}" : "")}", Of("Timestamp")));
        }

        return sessions;
    }

    /// <summary>Everything that would matter if a stranger had added it.</summary>
    /// <exception cref="ProcessFailedException">Something cannot be read.</exception>
    public async Task<IReadOnlyList<Fact>> FactsAsync(CancellationToken cancellation)
    {
        var facts = new List<Fact>();
        foreach (var account in Accounts().Where(a => !a.IsExpired))
        {
            var subject = $"account:{account.Name}";
            if (account.HasShell)
            {
                facts.Add(new Fact(subject, $"{subject}/login", $"The account {account.Name} (id {account.Id}) can sign in"));
                facts.AddRange(account.AdminBy.Select(by => new Fact(subject, $"{subject}/admin/{by}", $"{account.Name} is an administrator ({by})")));
            }

            facts.AddRange(account.Keys.DistinctBy(k => k.Fingerprint).Select(k => new Fact(subject, KeyFact(account.Name, k.Fingerprint), $"The SSH key {Describe(k)} opens {account.Name}")));
        }

        foreach (var file in SudoFiles())
            facts.Add(new Fact($"sudo:{Path.GetFileName(file)}", $"sudo:{Path.GetFileName(file)}/{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(root + file)))[..16]}", $"The sudo rules in {file} give rights to somebody"));
        foreach (var port in await PortsAsync(cancellation))
        {
            var subject = port.Port < FirstPassingPort || port.Container.Length > 0 || port.Program.Length == 0 ? $"port:{port.Port}" : $"port:{port.Program}";
            facts.Add(new Fact(subject, subject, $"Port {port.Port} is open for other machines, {Describe(port)}"));
        }

        return facts;
    }

    public static string KeyFact(string account, string fingerprint) => $"account:{account}/key/{fingerprint}";

    public static string Describe(SshKey key) => $"{key.Fingerprint}{(key.Comment.Length > 0 ? $" ({key.Comment})" : "")}";

    public static string Describe(OpenPort port) => port.Container.Length > 0 ? $"by the container {port.Container}" : port.Program.Length > 0 ? $"by the program {port.Program}" : "by an unknown program";

    internal List<string> SudoFiles()
    {
        var folder = root + "/etc/sudoers.d";
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(f => $"/etc/sudoers.d/{Path.GetFileName(f)}").Where(f => !f.EndsWith("/README", StringComparison.Ordinal)).Order(StringComparer.Ordinal) : Enumerable.Empty<string>();
        return [.. File.Exists(root + "/etc/sudoers") ? ["/etc/sudoers"] : Array.Empty<string>(), .. files];
    }

    private IEnumerable<string[]> Table(string file) => Read($"/etc/{file}").Split('\n').Select(l => l.Split(':'));

    private string Read(string file) => File.ReadAllText(root + file);
}
