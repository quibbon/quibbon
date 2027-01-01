using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Security;

public enum HardeningLevel
{
    /// <summary>Worth doing, but no problem of its own.</summary>
    Tip,
    Important,

    /// <summary>A stranger may get in with it.</summary>
    Urgent,
}

/// <summary>One thing that makes it easier to break into this server than it has to be.</summary>
/// <param name="Name">Stays the same for the same weakness, such as <c>port-6379</c>.</param>
/// <param name="State">How it is now. When somebody accepted it and this changes, it is a new question.</param>
/// <param name="Area">The check that found it.</param>
public sealed record HardeningItem(string Name, string State, string Area, HardeningLevel Level, string Title, string Why)
{
    public IReadOnlyList<ManualStep> Steps { get; init; } = [];

    /// <summary>A person said that it is meant to be so.</summary>
    public bool IsAccepted { get; init; }
}

/// <param name="Checked">The areas that were looked at.</param>
/// <param name="NotChecked">The others, each with the reason.</param>
public sealed record HardeningReport(DateTimeOffset At, IReadOnlyList<HardeningItem> Items, IReadOnlyList<string> Checked, IReadOnlyList<string> NotChecked);

public interface IHardeningChecks
{
    /// <param name="before">The report before this one. What it found in an area that cannot be read now still counts.</param>
    Task<HardeningReport> RunAsync(HardeningReport? before, CancellationToken cancellation);
}

/// <summary>
/// Looks at how this Linux server is set up, by fixed rules. It only reads. Each area stands alone, so one that cannot be read does not hide the others.
/// </summary>
/// <param name="root">Where the files are. Empty for this server.</param>
public sealed partial class HardeningChecks(IProcessRunner runner, DockerClient docker, AccessReader access, ServerChanges changes, Settings settings, TimeProvider clock, string root) : IHardeningChecks
{
    private const string Ssh = "SSH", Firewall = "firewall", Ports = "open ports", Accounts = "accounts", Files = "file permissions", Updates = "updates", Containers = "containers";
    private const int MostNamed = 8;
    private static readonly string[] SecretFiles = ["/etc/shadow", "/etc/gshadow"], ImportantFiles = ["/etc/passwd", "/etc/group", "/etc/ssh/sshd_config", "/etc/crontab"], ProgramFolders = ["/etc", "/usr/local/bin", "/usr/local/sbin"];
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(20);

    /// <summary>Services that do not belong on the internet. The first ones often let everybody in without a password.</summary>
    internal static readonly Dictionary<int, (string Name, HardeningLevel Level)> NotForStrangers = new()
    {
        [2375] = ("the control of Docker without a password", HardeningLevel.Urgent), [23] = ("Telnet", HardeningLevel.Urgent), [6379] = ("Redis", HardeningLevel.Urgent), [11211] = ("Memcached", HardeningLevel.Urgent),
        [27017] = ("MongoDB", HardeningLevel.Urgent), [9200] = ("Elasticsearch", HardeningLevel.Urgent), [2379] = ("etcd", HardeningLevel.Urgent),
        [3306] = ("MySQL or MariaDB", HardeningLevel.Important), [5432] = ("PostgreSQL", HardeningLevel.Important), [1433] = ("SQL Server", HardeningLevel.Important), [1521] = ("Oracle", HardeningLevel.Important), [5984] = ("CouchDB", HardeningLevel.Important),
        [5672] = ("RabbitMQ", HardeningLevel.Important), [15672] = ("the administration of RabbitMQ", HardeningLevel.Important), [11434] = ("Ollama", HardeningLevel.Important), [21] = ("FTP, which sends passwords unencrypted", HardeningLevel.Important),
        [139] = ("Windows file sharing", HardeningLevel.Important), [445] = ("Windows file sharing", HardeningLevel.Important), [2049] = ("NFS file sharing", HardeningLevel.Important), [873] = ("rsync", HardeningLevel.Important), [5900] = ("VNC", HardeningLevel.Important),
        [111] = ("rpcbind, which only NFS needs", HardeningLevel.Tip),
    };

    public Task<HardeningReport> RunAsync(HardeningReport? before, CancellationToken cancellation) => RunAreasAsync(
        [(Ssh, SshAsync), (Firewall, FirewallAsync), (Ports, PortsAsync), (Accounts, AccountsAsync), (Files, FilesAsync), (Updates, UpdatesAsync), (Containers, ContainersAsync)], before, clock, cancellation);

    internal static async Task<HardeningReport> RunAreasAsync(IReadOnlyList<(string Name, Func<CancellationToken, Task<IEnumerable<HardeningItem>>> Look)> areas, HardeningReport? before, TimeProvider clock, CancellationToken cancellation)
    {
        List<HardeningItem> items = [];
        List<string> done = [], not = [];
        foreach (var (name, look) in areas)
        {
            try
            {
                items.AddRange((await look(cancellation)).ToList());
                done.Add(name);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                not.Add($"{name}: {Text.OneLine(e.Message, 200)}");
                items.AddRange(before?.Items.Where(i => i.Area == name) ?? []);
            }
        }

        return new HardeningReport(clock.GetUtcNow(), [.. items.OrderByDescending(i => i.Level).ThenBy(i => i.Name, StringComparer.Ordinal)], done, not);
    }

    // ---- SSH ----

    private async Task<IEnumerable<HardeningItem>> SshAsync(CancellationToken cancellation)
    {
        if (!File.Exists(root + "/usr/sbin/sshd")) return [];
        var forRoot = await SshForAsync("root", cancellation);
        var ports = forRoot["port"].Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToHashSet();
        if (!(await access.PortsAsync(cancellation, onlyPublic: true)).Any(p => ports.Contains(p.Port) && p.Container.Length == 0)) return [];

        var items = new List<HardeningItem>();
        var accounts = access.Accounts();
        List<string> open = [];
        foreach (var account in accounts.Where(a => a.CanSignIn && a.HasPassword))
        {
            var its = account.Name == "root" ? forRoot : await SshForAsync(account.Name, cancellation);
            if (TakesPassword(its) && Lets(its, account.Name) && !(account.Id == 0 && its["permitrootlogin"].FirstOrDefault() != "yes")) open.Add(account.Name);
        }

        if (open.Count > 0)
        {
            var hasRoot = open.Contains("root");
            var withoutKey = accounts.Where(a => open.Contains(a.Name) && a.Keys.Count == 0).Select(a => a.Name).ToList();
            items.Add(new HardeningItem("ssh-password", string.Join(',', open.Order(StringComparer.Ordinal)), Ssh, hasRoot ? HardeningLevel.Urgent : HardeningLevel.Important,
                $"SSH lets {Named(open)} sign in with a password",
                $"Programs guess passwords on every public server, all day long.{(hasRoot ? " They try root most of all, and it has all rights." : "")} An SSH key cannot be guessed.")
            {
                Steps = [
                    new ManualStep($"Make sure that you can sign in with an SSH key, and keep that window open until the end.{(withoutKey.Count > 0 ? $" There is no key yet for {Named(withoutKey)}, so without one they are locked out." : "")}", ""),
                    .. OwnSshSettings("PasswordAuthentication no", "KbdInteractiveAuthentication no"),
                ],
            });
        }

        if (forRoot["permitemptypasswords"].Contains("yes"))
            items.Add(new HardeningItem("ssh-empty-password", "yes", Ssh, HardeningLevel.Urgent, "SSH lets accounts without a password in", "An account whose password is empty is open to everybody.") { Steps = OwnSshSettings("PermitEmptyPasswords no") });
        var old = forRoot["ciphers"].Concat(forRoot["kexalgorithms"]).SelectMany(l => l.Split(',')).Where(c => c.EndsWith("-cbc", StringComparison.Ordinal) || c.StartsWith("arcfour", StringComparison.Ordinal) || c.EndsWith("-sha1", StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal).ToList();
        if (old.Count > 0)
            items.Add(new HardeningItem("ssh-old-encryption", string.Join(',', old), Ssh, HardeningLevel.Tip, "SSH still accepts old encryption", $"It accepts {Named(old)}. New programs no longer need these.") { Steps = [new ManualStep("Take the lines Ciphers and KexAlgorithms out of the settings of SSH, unless an old program needs them.", "")] });
        return items;
    }

    /// <summary>What counts for somebody who comes from the internet, with everything that the files of the settings include.</summary>
    private async Task<ILookup<string, string>> SshForAsync(string account, CancellationToken cancellation)
    {
        // The addresses are examples that belong to nobody. An account name with a comma would change what is asked, and useradd allows none.
        var result = await runner.RunAsync("/usr/sbin/sshd", ["-T", "-C", $"user={account},host=visitor.invalid,addr=203.0.113.1,laddr=192.0.2.1,lport=22"], Quick, cancellation);
        if (result.ExitCode != 0) throw new ProcessFailedException($"sshd does not show its settings: {Text.OneLine(result.Combined, 200)}");
        return result.Output.Split('\n').Select(l => l.Trim().Split(' ', 2)).Where(p => p.Length == 2).ToLookup(p => p[0].ToLowerInvariant(), p => p[1]);
    }

    private static bool TakesPassword(ILookup<string, string> ssh)
    {
        bool Is(string key) => ssh[key].FirstOrDefault() == "yes";
        // Such as "publickey,password": then the password alone is not enough.
        var isEnough = ssh["authenticationmethods"].SelectMany(m => m.Split(' ')).ToList() is not { Count: > 0 } ways || ways.Exists(w => w == "any" || w.Split(',').All(s => s.StartsWith("password", StringComparison.Ordinal) || s.StartsWith("keyboard-interactive", StringComparison.Ordinal)));
        return isEnough && (Is("passwordauthentication") || ((Is("kbdinteractiveauthentication") || Is("challengeresponseauthentication")) && Is("usepam")));
    }

    /// <summary>AllowUsers and DenyUsers. Groups are not looked at, so with those a person has to say that it is fine.</summary>
    private static bool Lets(ILookup<string, string> ssh, string account)
    {
        bool IsIn(string key) => ssh[key].SelectMany(v => v.Split(' ')).Any(p => Regex.IsMatch(account, $"^{Regex.Escape(p.Split('@')[0]).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal)}$", RegexOptions.NonBacktracking));
        return (!ssh["allowusers"].Any() || IsIn("allowusers")) && !ssh["denyusers"].Any(d => !d.Contains('@', StringComparison.Ordinal) && IsIn("denyusers"));
    }

    private List<ManualStep> OwnSshSettings(params string[] lines)
    {
        const string Main = "/etc/ssh/sshd_config", Folder = "/etc/ssh/sshd_config.d";
        // The first value counts, so a file that is read first wins against those of the hosting company.
        var hasFolder = Directory.Exists(root + Folder) && File.Exists(root + Main) && File.ReadLines(root + Main).TakeWhile(l => !l.TrimStart().StartsWith("Match", StringComparison.OrdinalIgnoreCase)).Any(l => IncludesFolder().IsMatch(l));
        var service = File.Exists(root + "/etc/debian_version") ? "ssh" : "sshd";
        return
        [
            hasFolder ? new ManualStep("Write the setting into a file of its own.", $"printf '{string.Join("\\n", lines)}\\n' | sudo tee {Folder}/00-hardening.conf")
                : new ManualStep($"Set this in {Main}, above every line that begins with Match: {string.Join(" and ", lines)}", ""),
            new ManualStep("Check the settings, and load them only if they are right.", $"sudo sshd -t && sudo systemctl reload {service}"),
            new ManualStep("Try in a new window whether you can still sign in.", ""),
        ];
    }

    [GeneratedRegex(@"^\s*Include\s+.*sshd_config\.d/\*\.conf", RegexOptions.IgnoreCase)]
    private static partial Regex IncludesFolder();

    // ---- Firewall and ports ----

    private async Task<IEnumerable<HardeningItem>> FirewallAsync(CancellationToken cancellation)
    {
        var wall = await WallAsync(cancellation);
        var known = await PublicPortsAsync(cancellation);
        if (!wall.IsOn)
        {
            var wanted = known.Where(p => p.Container.Length == 0 && !NotForStrangers.ContainsKey(p.Port)).Select(p => p.Port).Take(15).ToList();
            return [new HardeningItem("firewall", "none", Firewall, HardeningLevel.Important, "No firewall protects this server",
                "Every program that opens a port can be reached at once, also one that was started by mistake. Quibbon cannot see a firewall of your hosting company. If you have one there, mark this as intended.")
            {
                Steps =
                [
                    new ManualStep("Easiest is a firewall at your hosting company, if it offers one. Otherwise, on Debian and Ubuntu, install ufw.", "sudo apt install ufw"),
                    new ManualStep("Allow what has to stay reachable. These are the ports of programs that are open now, so leave out what nobody needs. Without the one of SSH, you lock yourself out.", wanted.Count == 0 ? "" : $"sudo ufw allow {string.Join(',', wanted)}/tcp"),
                    new ManualStep("Switch it on. It does not cover the ports of containers, because Docker goes around it.", "sudo ufw enable"),
                ],
            }];
        }

        return wall.IsOnForIpv6 || !HasPublicIpv6() ? [] : [new HardeningItem("firewall-ipv6", "none", Firewall, HardeningLevel.Important, "The firewall does not cover IPv6",
            "It only looks at IPv4, but this server also has a public IPv6 address. There, every open port can be reached.") { Steps = [new ManualStep("Add the same rules for IPv6. With ufw, set IPV6=yes in /etc/default/ufw and start it again.", "")] }];
    }

    private async Task<IEnumerable<HardeningItem>> PortsAsync(CancellationToken cancellation)
    {
        var ports = await PublicPortsAsync(cancellation);
        if (!ports.Any(p => NotForStrangers.ContainsKey(p.Port))) return [];
        var wall = await WallAsync(cancellation);
        // Docker sends the traffic of its ports on before the usual rules see it.
        return ports.Where(p => NotForStrangers.ContainsKey(p.Port) && (p.Container.Length > 0 ? !wall.CoversContainers : !wall.IsOn || wall.Allows(p.Port))).Select(p =>
        {
            var (what, level) = NotForStrangers[p.Port];
            var isContainer = p.Container.Length > 0;
            return new HardeningItem($"port-{p.Port}", AccessReader.Describe(p), Ports, level, $"Port {p.Port} is open for everybody",
                $"It is usually {what}, and here it is opened {AccessReader.Describe(p)}. Strangers should not reach it.{(isContainer && wall.IsOn ? " The firewall does not help, because Docker goes around it." : "")} Quibbon cannot see a firewall of your hosting company.")
            {
                Steps = isContainer
                    ? [new ManualStep($"Publish the port only for this server: in the compose file, write 127.0.0.1:{p.Port}: in front of the port of the container. If only other containers use it, leave the port out completely.", ""), new ManualStep("Start the container again with that. It keeps the data in its volumes.", "")]
                    : [new ManualStep($"Let the program listen only on 127.0.0.1, in its own settings. If you do not need it, remove it.", ""), new ManualStep($"See what listens there.", $"sudo ss -ltnp 'sport = :{p.Port}'")],
            };
        });
    }

    /// <summary>Without those that Quibbon closed, or that the settings leave out.</summary>
    private async Task<List<OpenPort>> PublicPortsAsync(CancellationToken cancellation) =>
        (await access.PortsAsync(cancellation, onlyPublic: true)).Where(p => !settings.Monitor.Security.IgnorePorts.Contains(p.Port) && !changes.ClosedPorts.Contains(p.Port)).ToList();

    private static bool HasPublicIpv6() => Actions.NeverBlock.OwnAddresses().Any(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !Actions.NeverBlock.IsPrivate(a));

    private async Task<Wall> WallAsync(CancellationToken cancellation)
    {
        async Task<string?> AskAsync(string program, params string[] arguments)
        {
            try
            {
                var result = await runner.RunAsync(program, arguments, Quick, cancellation);
                return result.ExitCode == 0 ? result.Output : null;
            }
            catch (ProcessFailedException e) when (e.NotStarted)
            {
                // Without the program, nobody set up anything with it.
                return "";
            }
        }

        var (nft, four, six) = (await AskAsync("nft", "-n", "list", "ruleset"), await AskAsync("iptables", "-w", "5", "-S"), await AskAsync("ip6tables", "-w", "5", "-S"));
        var wall = Wall.Read(nft ?? "", four ?? "", six ?? "");
        return wall.IsOn || (nft is not null && four is not null) ? wall : throw new ProcessFailedException("The rules of the firewall cannot be read.");
    }

    /// <summary>What the rules of the firewall mean, as far as that can be said without following every single one.</summary>
    /// <param name="CoversContainers">Somebody also filters what goes to containers.</param>
    internal sealed record Wall(bool IsOn, bool IsOnForIpv6, bool CoversContainers, IReadOnlyList<(int From, int To)> Allowed)
    {
        public bool Allows(int port) => Allowed.Any(a => port >= a.From && port <= a.To);

        /// <param name="nft">All rules in the words of nft, which also has those of a new iptables.</param>
        /// <param name="four">The rules of iptables, in its own words.</param>
        /// <param name="six">Those of ip6tables.</param>
        public static Wall Read(string nft, string four, string six)
        {
            bool isFour = false, isSix = false, covers = false;
            string family = "", hook = "";
            var allowed = new List<(int, int)>();
            foreach (var line in nft.Split('\n').Select(l => Counter().Replace(l.Trim(), "").Trim()))
            {
                if (line.StartsWith("table ", StringComparison.Ordinal)) (family, hook) = (line.Split(' ')[1], "");
                else if (line.StartsWith("chain ", StringComparison.Ordinal)) hook = "";
                else if (line.Contains(" hook ", StringComparison.Ordinal)) hook = line.Contains(" hook input ", StringComparison.Ordinal) ? "input" : line.Contains(" hook forward ", StringComparison.Ordinal) ? "forward" : "";
                var closes = hook.Length > 0 && (line.Contains("policy drop", StringComparison.Ordinal) || ClosesAll().IsMatch(line));
                if (closes && hook == "input") (isFour, isSix) = (isFour || family is "ip" or "inet", isSix || family is "ip6" or "inet");
                // In the tables of iptables, Docker does this itself and then lets its own ports through.
                if (closes && hook == "forward" && family == "inet") covers = true;
                if (line.EndsWith("accept", StringComparison.Ordinal) && !line.Contains(" saddr ", StringComparison.Ordinal) && !line.Contains(" daddr ", StringComparison.Ordinal) && NftPorts().Match(line) is { Success: true } ports) allowed.AddRange(Ranges(ports.Groups[1].Value, '-'));
            }

            bool Closes(string rules) => rules.Split('\n').Select(l => l.Trim()).Any(l => l == "-P INPUT DROP" || l == "-A INPUT -j DROP" || l.StartsWith("-A INPUT -j REJECT", StringComparison.Ordinal));
            foreach (var line in four.Split('\n').Select(l => l.Trim()))
            {
                if (line.EndsWith("-j ACCEPT", StringComparison.Ordinal) && !line.Contains(" -s ", StringComparison.Ordinal) && !line.Contains(" -d ", StringComparison.Ordinal) && IptablesPorts().Match(line) is { Success: true } ports) allowed.AddRange(Ranges(ports.Groups[1].Value, ':'));
                // Quibbon itself writes rules there for one address or one port.
                if (line.StartsWith("-A DOCKER-USER ", StringComparison.Ordinal) && (line.Contains("-j DROP", StringComparison.Ordinal) || line.Contains("-j REJECT", StringComparison.Ordinal)) && !line.Contains(" -s ", StringComparison.Ordinal) && !line.Contains("--ctorigdstport", StringComparison.Ordinal)) covers = true;
            }

            return new Wall(isFour || Closes(four), isSix || Closes(six), covers, allowed);
        }

        private static IEnumerable<(int, int)> Ranges(string text, char between)
        {
            foreach (var part in text.Trim('{', '}', ' ').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var ends = part.Split(between);
                if (int.TryParse(ends[0], CultureInfo.InvariantCulture, out var from) && int.TryParse(ends[^1], CultureInfo.InvariantCulture, out var to)) yield return (from, to);
            }
        }
    }

    [GeneratedRegex(@"counter packets \d+ bytes \d+ ?")]
    private static partial Regex Counter();

    /// <summary>A rule without any condition.</summary>
    [GeneratedRegex(@"^(drop|reject( with .*)?)$")]
    private static partial Regex ClosesAll();

    [GeneratedRegex(@"\btcp dport (\{[^}]*\}|[\d-]+)")]
    private static partial Regex NftPorts();

    [GeneratedRegex(@"-p tcp .*--dports? ([\d,:]+)")]
    private static partial Regex IptablesPorts();

    // ---- Accounts and files ----

    private Task<IEnumerable<HardeningItem>> AccountsAsync(CancellationToken cancellation)
    {
        var items = new List<HardeningItem>();
        var secrets = access.Secrets();
        var open = secrets.Where(s => s.Secret.Length == 0).Select(s => s.Account).ToList();
        if (open.Count > 0)
            items.Add(new HardeningItem("account-empty-password", string.Join(',', open), Accounts, HardeningLevel.Urgent, $"No password is needed for {Named(open)}", "Everybody who reaches a sign-in of this server gets in, and so does every program that already runs here.")
            {
                Steps = [new ManualStep("Lock the password of each one. SSH keys still work.", $"sudo passwd -l {open[0]}")],
            });
        var weak = secrets.Where(s => s.Secret.StartsWith("$1$", StringComparison.Ordinal) || (s.Secret.Length == 13 && s.Secret[0] is not ('$' or '!' or '*'))).Select(s => s.Account).ToList();
        if (weak.Count > 0)
            items.Add(new HardeningItem("account-old-password", string.Join(',', weak), Accounts, HardeningLevel.Important, $"The password of {Named(weak)} is stored in an outdated way", "Whoever gets a copy of the file with the passwords finds these out quickly.") { Steps = [new ManualStep("Set each password again. The system then stores it in the way of today.", $"sudo passwd {weak[0]}")] });
        var roots = access.Accounts().Where(a => a is { Id: 0, CanSignIn: true } && a.Name != "root").Select(a => a.Name).ToList();
        if (roots.Count > 0)
            items.Add(new HardeningItem("account-second-root", string.Join(',', roots), Accounts, HardeningLevel.Important, $"There is a second root: {Named(roots)}", "It has the id 0 and so all rights, without sudo and without a trace of who did something. Intruders like to leave such an account.") { Steps = [new ManualStep("If nobody knows it, find out where it came from before you remove it.", "")] });
        return Task.FromResult<IEnumerable<HardeningItem>>(items);
    }

    private async Task<IEnumerable<HardeningItem>> FilesAsync(CancellationToken cancellation)
    {
        var keys = Directory.Exists(root + "/etc/ssh") ? Directory.GetFiles(root + "/etc/ssh", "ssh_host_*_key").Select(f => $"/etc/ssh/{Path.GetFileName(f)}") : [];
        List<string> secret = [.. SecretFiles.Concat(keys).Where(f => File.Exists(root + f))];
        List<string> all = [.. secret, .. ImportantFiles.Where(f => File.Exists(root + f)), .. access.SudoFiles()];
        List<string> readable = [], writable = [];
        if (all.Count > 0)
        {
            var stat = await runner.RunAsync("stat", ["-L", "-c", "%a %U %G %n", "--", .. all.Select(f => root + f)], Quick, cancellation);
            if (stat.ExitCode != 0) throw new ProcessFailedException($"The permissions cannot be read: {Text.OneLine(stat.Combined, 200)}");
            foreach (var fields in stat.Output.Split('\n').Select(l => l.Trim().Split(' ', 4)).Where(f => f.Length == 4))
            {
                var (mode, file) = (Convert.ToInt32(fields[0], 8), fields[3][root.Length..]);
                if (secret.Contains(file) && (mode & 4) != 0) readable.Add(file);
                if (fields[1] != "root" || (mode & 2) != 0 || ((mode & 16) != 0 && fields[2] != "root")) writable.Add(file);
            }
        }

        var folders = ProgramFolders.Where(f => Directory.Exists(root + f)).Select(f => root + f).ToList();
        if (folders.Count > 0)
        {
            var found = await runner.RunAsync("find", [.. folders, "-xdev", "-type", "f", "-perm", "-0002"], Quick, cancellation);
            if (found.ExitCode != 0) throw new ProcessFailedException($"The permissions cannot be read: {Text.OneLine(found.Combined, 200)}");
            writable = [.. writable.Union(found.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > root.Length).Select(l => l[root.Length..]))];
        }

        var items = new List<HardeningItem>();
        if (readable.Count > 0)
            items.Add(new HardeningItem("files-readable", string.Join(',', readable), Files, HardeningLevel.Urgent, "Every account can read secrets of this server", $"This is about {Named(readable)}. Whoever gets into any program here can copy the stored passwords or the identity of the server.") { Steps = [new ManualStep("Take the right to read away from the others, for each of the files.", $"sudo chmod o-rwx {Quoted(readable[0])}")] });
        if (writable.Count > 0)
            items.Add(new HardeningItem("files-writable", string.Join(',', writable.Order(StringComparer.Ordinal)), Files, HardeningLevel.Urgent, "Accounts without rights can change important files", $"This is about {Named(writable)}. Whoever gets into a program here could use them to get all rights.")
            {
                Steps = [new ManualStep("See who may change them.", $"ls -l {Quoted(writable[0])}"), new ManualStep("Give each file back to root, and take the right to write away from the others.", $"sudo chown root {Quoted(writable[0])} && sudo chmod go-w {Quoted(writable[0])}")],
            });
        return items;
    }

    // ---- Updates ----

    private async Task<IEnumerable<HardeningItem>> UpdatesAsync(CancellationToken cancellation)
    {
        var items = new List<HardeningItem>();
        if (EndOfUpdates() is { } end && end.Day < DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime))
            items.Add(new HardeningItem("system-too-old", end.System, Updates, HardeningLevel.Urgent, $"{end.System} gets no more security updates", string.Create(CultureInfo.InvariantCulture, $"The usual support ended on {end.Day:yyyy-MM-dd}. New holes stay open since then. If you pay for longer support, mark this as intended."))
            {
                Steps = [new ManualStep("Make a backup, and then move to a newer version of the system. Often it is safer to set up a new server and move over.", "")],
            });

        if (!File.Exists(root + AptPackages.Program)) return items;
        var config = await runner.RunAsync("apt-config", ["dump"], Quick, cancellation);
        if (config.ExitCode != 0) throw new ProcessFailedException($"The settings of apt cannot be read: {Text.OneLine(config.Combined, 200)}");
        string Of(string key) => config.Output.Split('\n').LastOrDefault(l => l.StartsWith($"APT::Periodic::{key} ", StringComparison.OrdinalIgnoreCase))?.Split('"') is [_, var value, ..] ? value : "";
        if (!File.Exists(root + "/usr/bin/unattended-upgrade") || Of("Unattended-Upgrade") is "" or "0" || Of("Enable") == "0")
            items.Add(new HardeningItem("updates-by-hand", "off", Updates, HardeningLevel.Tip, "Security updates do not install by themselves", "Quibbon tells you when one waits for some days, and can install it when you approve. Without that, it waits until somebody has time.")
            {
                Steps = [new ManualStep("Install the program that does it.", "sudo apt install unattended-upgrades"), new ManualStep("Switch it on.", "sudo dpkg-reconfigure -plow unattended-upgrades")],
            });
        return items;
    }

    /// <summary>The system knows its own dates: Debian and Ubuntu in a list that comes with their updates, others in os-release.</summary>
    private (string System, DateOnly Day)? EndOfUpdates()
    {
        if (!File.Exists(root + "/etc/os-release")) return null;
        var release = File.ReadLines(root + "/etc/os-release").Select(l => l.Split('=', 2)).Where(p => p.Length == 2).DistinctBy(p => p[0]).ToDictionary(p => p[0], p => p[1].Trim('"', '\''));
        var system = Text.OneLine(release.GetValueOrDefault("PRETTY_NAME", "This system"), 60);
        if (Day(release.GetValueOrDefault("SUPPORT_END", "")) is { } said) return (system, said);
        var list = $"{root}/usr/share/distro-info/{release.GetValueOrDefault("ID", "")}.csv";
        if (release.GetValueOrDefault("ID") is not ("debian" or "ubuntu") || !File.Exists(list) || release.GetValueOrDefault("VERSION_CODENAME") is not { Length: > 0 } name) return null;
        var rows = File.ReadLines(list).Select(l => l.Split(',')).ToList();
        if (rows.Count == 0 || Array.IndexOf(rows[0], "series") is not (>= 0 and var series) || rows.Find(r => r.Length > series && r[series] == name) is not { } row) return null;
        // Those that cost money or need an account are not among them.
        var days = rows[0].Select((title, i) => title is "eol" or "eol-server" or "eol-lts" && i < row.Length ? Day(row[i]) : null).OfType<DateOnly>().ToList();
        return days.Count == 0 ? null : (system, days.Max());

        static DateOnly? Day(string text) => DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
    }

    // ---- Containers ----

    private async Task<IEnumerable<HardeningItem>> ContainersAsync(CancellationToken cancellation)
    {
        if (!DockerClient.IsHere) return [];
        var items = new List<HardeningItem>();
        foreach (var name in (await docker.ListAsync(cancellation)).Select(c => c?["Names"]?[0]?.ToString().TrimStart('/')).OfType<string>().Order(StringComparer.Ordinal))
            if (await docker.InspectAsync(name, cancellation) is { } container && Judge(name, container) is { } item) items.Add(item);
        return items;
    }

    /// <returns>Null when a break-in there stays there.</returns>
    internal static HardeningItem? Judge(string name, JsonNode container)
    {
        var host = container["HostConfig"];
        List<string> why = [];
        if (host?["Privileged"]?.GetValue<bool>() == true) why.Add("it runs as privileged");
        var more = (host?["CapAdd"] as JsonArray ?? []).Select(c => c?.ToString().ToUpperInvariant().Replace("CAP_", "", StringComparison.Ordinal)).Where(c => c is "ALL" or "SYS_ADMIN" or "SYS_MODULE" or "SYS_PTRACE").ToList();
        if (more.Count > 0) why.Add($"it has the extra rights {string.Join(", ", more)}");
        if (host?["PidMode"]?.ToString() == "host") why.Add("it sees all programs of the server");
        foreach (var mount in container["Mounts"] as JsonArray ?? [])
        {
            var source = mount?["Source"]?.ToString().TrimEnd('/') ?? "";
            // Only reading does not help: over the socket, it can still start anything.
            if (source is "/var/run/docker.sock" or "/run/docker.sock") why.Add("it can control Docker");
            else if (mount?["Type"]?.ToString() == "bind" && mount["RW"]?.GetValue<bool>() == true && source is "" or "/etc" or "/root" or "/boot" or "/usr" or "/var" or "/home") why.Add($"it can write to {(source.Length == 0 ? "/" : source)} of the server");
        }

        return why.Count == 0 ? null : new HardeningItem($"container-{name}", string.Join("; ", why.Order(StringComparer.Ordinal)), Containers, HardeningLevel.Important, $"The container {name} has rights over the whole server",
            $"The reason: {string.Join(", and ", why)}. Whoever breaks into this container can take over the server. Some programs need this, such as those that manage or measure containers. Then mark it as intended.")
        {
            Steps = [new ManualStep("If the program does not need this, take it out of the compose file or the command of the container, and create the container again.", "")],
        };
    }

    private static string Named(IReadOnlyList<string> all) => string.Join(", ", all.Take(MostNamed).Select(n => Text.OneLine(n, 100))) + (all.Count > MostNamed ? $" and {all.Count - MostNamed} more" : "");

    /// <summary>A file name may hold anything, and this is a line for a terminal.</summary>
    private static string Quoted(string file) => file.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-') ? file : $"'{Text.OneLine(file, 200).Replace("'", "'\\''", StringComparison.Ordinal)}'";
}
