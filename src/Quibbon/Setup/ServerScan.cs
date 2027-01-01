using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Kits;
using Quibbon.Metrics;
using Quibbon.Platform;
using Quibbon.Watches;

namespace Quibbon.Setup;

/// <param name="Services">Names for <c>monitor.services</c>, containers included.</param>
/// <param name="WebServer">The one service or container that serves the websites, if that is clear.</param>
/// <param name="Websites">Host names that answered over HTTPS.</param>
/// <param name="Silent">Host names that did not.</param>
/// <param name="OperatorAddress">Where the person who runs the setup is connected from.</param>
/// <param name="Notes">What could not be looked at.</param>
public sealed record ScanResult(
    IReadOnlyList<string> Services, string? WebServer, IReadOnlyList<string> Websites, IReadOnlyList<string> Silent, IReadOnlyList<NamedPath> Logs,
    IReadOnlyList<NamedPath> Directories, IReadOnlyList<CleanupTarget> Cleanup, bool Docker, bool Firewall, string? OperatorAddress, IReadOnlyList<string> OllamaModels, IReadOnlyList<string> Notes)
{
    /// <summary>The applications that a kit knows.</summary>
    public IReadOnlyList<KitUse> Kits { get; init; } = [];

    /// <summary>What else runs. A person may choose from it.</summary>
    public IReadOnlyList<RunningService> Others { get; init; } = [];
}

/// <summary>Looks at what runs on this server, to propose settings for it. It only reads.</summary>
public sealed partial class ServerScan(IProcessRunner runner, DockerClient docker, WebsiteChecker? websites = null)
{
    public const string OllamaUrl = "http://localhost:11434";
    private const string RunAs = "{runAs}";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private static readonly string[] NginxFolders = ["/etc/nginx/sites-enabled", "/etc/nginx/conf.d"];
    private static readonly string[] WebServers = ["nginx", "apache2", "httpd", "caddy", "traefik", "haproxy", "W3SVC"];

    private static readonly HashSet<string> KnownLinux = new(StringComparer.Ordinal)
    {
        "nginx", "apache2", "httpd", "caddy", "traefik", "haproxy", "varnish", "mysql", "mysqld", "mariadb", "postgresql", "mongod", "redis", "redis-server", "valkey", "memcached",
        "rabbitmq-server", "elasticsearch", "opensearch", "docker", "podman", "k3s", "tomcat9", "tomcat10", "postfix", "dovecot", "named", "ssh", "sshd", "fail2ban", "crowdsec", "ollama",
    };

    private sealed record Parts(List<string> Services, List<string> Containers, List<string> Web, List<KitUse> Kits, bool HasDocker, List<string> Notes)
    {
        public List<RunningService> Others { get; init; } = [];

        public string? WebServer => Web.Distinct().ToList() is [var only] ? only : null;

        public IReadOnlyList<string> All => [.. Services, .. Containers.Order(StringComparer.Ordinal)];
    }

    /// <summary>Only what the dashboard can add, for the page "Watched". Nothing goes out on the network.</summary>
    public async Task<FoundHere> LookAsync(CancellationToken cancellation)
    {
        var parts = await PartsAsync(cancellation);
        return new FoundHere(parts.All, HostsHere(parts.Notes), parts.WebServer, parts.Notes) { Kits = parts.Kits, Backups = FoundBackups.Look(DateTime.UtcNow), Others = parts.Others };
    }

    private async Task<Parts> PartsAsync(CancellationToken cancellation)
    {
        var notes = new List<string>();
        var (services, others) = await ServicesAsync(notes, cancellation);
        var web = services.Where(s => WebServers.Contains(s, StringComparer.OrdinalIgnoreCase)).ToList();

        var hasDocker = false;
        var containers = new List<string>();
        var kits = await KitsOfAsync(services, cancellation);
        try
        {
            foreach (var container in await docker.ListAsync(cancellation))
            {
                hasDocker = true;
                if (container?["Names"]?[0]?.ToString().TrimStart('/') is not { } name || !ServiceNames.IsValid(ServiceNames.OfContainer(name))) continue;
                // A container that nobody wants back after a reboot is a one-time job.
                var details = await docker.InspectAsync(name, cancellation);
                if (details?["HostConfig"]?["RestartPolicy"]?["Name"]?.ToString() is null or "" or "no") continue;
                if (KitFor(name, details["Config"]) is { } use && kits.TrueForAll(k => k.Name != use.Name)) kits.Add(use);
                containers.Add(ServiceNames.OfContainer(name));
                if (container["Ports"] is JsonArray ports && ports.Any(p => p?["PublicPort"]?.GetValue<int>() is 80 or 443)) web.Add(ServiceNames.OfContainer(name));
            }
        }
        catch (ProcessFailedException e)
        {
            if (hasDocker || File.Exists("/var/run/docker.sock")) notes.Add($"The containers could not be read. {e.Message}");
        }

        return new Parts(services, containers, web, kits, hasDocker, notes) { Others = others };
    }

    public async Task<ScanResult> RunAsync(CancellationToken cancellation)
    {
        if (websites is null) throw new InvalidOperationException("The setup visits the websites.");
        var parts = await PartsAsync(cancellation);
        var (web, notes) = (parts.Web, parts.Notes);
        var hosts = HostsHere(notes);
        var answers = await Task.WhenAll(hosts.Select(async h => (Host: h, (await websites.CheckAsync(new WebsiteSettings { Name = h, Url = $"https://{h}/" }, cancellation)).Up)));

        var logs = Existing(
            ("nginx-access", "/var/log/nginx/access.log"), ("nginx-error", "/var/log/nginx/error.log"), ("apache-access", "/var/log/apache2/access.log"),
            ("apache-error", "/var/log/apache2/error.log"), ("httpd-access", "/var/log/httpd/access_log"), ("httpd-error", "/var/log/httpd/error_log"), ("caddy", "/var/log/caddy/access.log"));
        logs.AddRange(WebLogFinder.OfIis().Select(l => new NamedPath { Name = $"iis-{NotForName().Replace(l[Iis.LogPrefix.Length..].ToLowerInvariant(), "-").Trim('-')}", Path = l }).DistinctBy(l => l.Name));
        logs.AddRange(web.Distinct().Where(ServiceNames.IsContainer).Select(w => new NamedPath { Name = ServiceNames.Plain(w), Path = w }));

        var directories = new List<NamedPath>();
        var cleanup = new List<CleanupTarget>();
        if (!OperatingSystem.IsWindows())
        {
            directories.Add(new NamedPath { Name = "var", Path = "/var" });
            cleanup.Add(new CleanupTarget { Name = "old-logs", Path = "/var/log", Pattern = "*.gz", OlderThanDays = 14, Recursive = true });
        }
        else if (Directory.Exists(@"C:\inetpub"))
        {
            directories.Add(new NamedPath { Name = "inetpub", Path = @"C:\inetpub" });
            if (Directory.Exists(@"C:\inetpub\logs\LogFiles"))
                cleanup.Add(new CleanupTarget { Name = "iis-logs", Path = @"C:\inetpub\logs\LogFiles", Pattern = "*.log", OlderThanDays = 14, Recursive = true });
        }

        var hasFirewall = OperatingSystem.IsWindows() || IptablesFirewall.IsInstalled;
        if (!hasFirewall) notes.Add($"{IptablesFirewall.Missing}. Then set harness.firewall.enabled to true in the settings.");

        return new ScanResult(parts.All, parts.WebServer, Hosts(true), Hosts(false), logs, directories, cleanup, parts.HasDocker,
            hasFirewall, OperatorAddress(), await OllamaModelsAsync(cancellation), notes) { Kits = parts.Kits, Others = parts.Others };

        List<string> Hosts(bool up) => answers.Where(a => a.Up == up).Select(a => a.Host).ToList();
        static List<NamedPath> Existing(params (string Name, string Path)[] files) => files.Where(f => File.Exists(f.Path)).Select(f => new NamedPath { Name = f.Name, Path = f.Path }).ToList();
    }

    private async Task<List<KitUse>> KitsOfAsync(IReadOnlyList<string> services, CancellationToken cancellation)
    {
        var kits = KitFiles.BuiltIn.SelectMany(k => services.Where(s => k.Find.Services.Contains(s.Split('@')[0])).Take(1).Select(_ => new KitUse { Kit = k.Name, Name = k.Name })).ToList();
        foreach (var kit in KitFiles.BuiltIn)
            foreach (var pattern in kit.Find.Services.Where(s => s.EndsWith(RunAs, StringComparison.Ordinal)))
                foreach (var service in services.Where(s => s.StartsWith(pattern[..^RunAs.Length], StringComparison.Ordinal) && s.Length > pattern.Length - RunAs.Length))
                {
                    var environment = (await runner.RunAsync("systemctl", ["show", "--property=Environment", "--value", "--", service], Timeout, cancellation)).Output;
                    kits.Add(ForAccount(kit, service[(pattern.Length - RunAs.Length)..], environment));
                }

        return kits;
    }

    /// <param name="environment">Of the service, as systemd shows it.</param>
    internal static KitUse ForAccount(Kit kit, string account, string environment)
    {
        var use = new KitUse { Kit = kit.Name, Name = NotForName().Replace($"{kit.Name}-{account}".ToLowerInvariant(), "-").Trim('-'), RunAs = account };
        // A value with a space would be in quotes. None of these has one.
        var own = environment.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim().Split('=', 2)).Where(e => e.Length == 2 && e[1].Length > 0).DistinctBy(e => e[0]).ToDictionary(e => e[0], e => e[1]);
        foreach (var variable in kit.Environment)
            if (variable.From.Select(own.GetValueOrDefault).FirstOrDefault(v => v is not null) is { } value) use.Environment[variable.Name] = value;
        return use;
    }

    /// <summary>Only the applications that a kit knows, for a server that was set up before there was one.</summary>
    /// <param name="notes">Gets what could not be read.</param>
    public async Task<IReadOnlyList<KitUse>> KitsAsync(List<string> notes, CancellationToken cancellation)
    {
        var kits = await KitsOfAsync((await ServicesAsync(notes, cancellation)).Chosen, cancellation);
        try
        {
            foreach (var container in await docker.ListAsync(cancellation))
                if (container?["Labels"]?[RestoreTests.Label] is null && container?["Names"]?[0]?.ToString().TrimStart('/') is { } name && ServiceNames.IsValid(ServiceNames.OfContainer(name)) && KitFor(name, (await docker.InspectAsync(name, cancellation))?["Config"]) is { } use) kits.Add(use);
        }
        catch (ProcessFailedException e)
        {
            if (File.Exists("/var/run/docker.sock")) notes.Add($"The containers could not be read. {e.Message}");
        }

        return kits;
    }

    /// <summary>Finds the kit by the name of the image, such as <c>postgres</c> in <c>registry.example.com/postgres:17-alpine</c>.</summary>
    internal static KitUse? KitFor(string container, JsonNode? config)
    {
        var image = config?["Image"]?.ToString().Split('/')[^1].Split(':', '@')[0];
        if (KitFiles.BuiltIn.FirstOrDefault(k => k.Find.Images.Contains(image)) is not { } kit) return null;
        var environment = (config?["Env"] as JsonArray ?? []).Select(e => e?.ToString().Split('=', 2)).Where(e => e?.Length == 2).DistinctBy(e => e![0]).ToDictionary(e => e![0], e => e![1]);
        var use = new KitUse { Kit = kit.Name, Name = NotForName().Replace(container.ToLowerInvariant(), "-").Trim('-'), In = ServiceNames.OfContainer(container) };
        foreach (var option in kit.Options)
            if (option.FromEnvironment.Length > 0 && environment.GetValueOrDefault(option.FromEnvironment) is { } value && value != option.Default && KitFiles.IsAllowed(value, option.Allowed)) use.Options[option.Name] = value;
        return use;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotForName();

    private async Task<(List<string> Chosen, List<RunningService> Others)> ServicesAsync(List<string> notes, CancellationToken cancellation)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WindowsServices.Choose(await Task.Run(WindowsServices.Running, cancellation));
            var running = (await runner.RunAsync("systemctl", ["list-units", "--type=service", "--state=running", "--no-legend", "--plain"], Timeout, cancellation)).Output
                .Split('\n').Select(l => l.TrimStart().Split(' ')[0]).Where(u => u.EndsWith(".service", StringComparison.Ordinal)).ToList();
            if (running.Count == 0) return ([], []);
            return ChooseServices((await runner.RunAsync("systemctl", ["show", "--property=Id,FragmentPath,Description", "--", .. running], Timeout, cancellation)).Output);
        }
        catch (Exception e) when (e is ProcessFailedException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            notes.Add($"The services could not be read. {e.Message}");
            return ([], []);
        }
    }

    /// <summary>Well-known server programs, and every service that somebody added to this server.</summary>
    internal static (List<string> Chosen, List<RunningService> Others) ChooseServices(string show)
    {
        var (chosen, others) = (new List<string>(), new List<RunningService>());
        foreach (var block in show.Replace("\r", "", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var values = block.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1].Trim());
            if (!values.TryGetValue("Id", out var id)) continue;
            var name = id.EndsWith(".service", StringComparison.Ordinal) ? id[..^".service".Length] : id;
            if (name is "quibbon" or "quibbon-helper" || !ServiceNames.IsValid(name)) continue;
            var program = name.Split('@')[0];
            var added = values.GetValueOrDefault("FragmentPath", "").StartsWith("/etc/systemd/system/", StringComparison.Ordinal);
            if (added || KnownLinux.Contains(program) || PhpFpm().IsMatch(program)) chosen.Add(name);
            else others.Add(new RunningService(name, values.GetValueOrDefault("Description", "")));
        }

        return (chosen.Distinct().Order(StringComparer.Ordinal).ToList(), others.DistinctBy(o => o.Name).OrderBy(o => o.Name, StringComparer.Ordinal).ToList());
    }

    private static List<string> HostsHere(List<string> notes) => OperatingSystem.IsWindows() ? IisHosts(notes) : LinuxHosts(notes);

    private static List<string> IisHosts(List<string> notes)
    {
        try
        {
            return File.Exists(Iis.Config) ? HostsOf(Iis.Load()) : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notes.Add($"The websites of IIS could not be read. {e.Message}");
            return [];
        }
    }

    /// <summary>The names in the bindings of IIS, such as <c>*:443:www.example.com</c>.</summary>
    internal static List<string> HostsOf(XDocument iis) =>
        [.. iis.Descendants("site").Descendants("binding").Where(b => b.Attribute("protocol")?.Value is "http" or "https")
            .Select(b => b.Attribute("bindingInformation")?.Value.Split(':')[^1].ToLowerInvariant() ?? "").Where(h => HostName().IsMatch(h)).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>The names in the certificates of Let's Encrypt and in the configuration of nginx.</summary>
    private static List<string> LinuxHosts(List<string> notes)
    {
        var hosts = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            if (Directory.Exists("/etc/letsencrypt/live"))
                foreach (var folder in Directory.GetDirectories("/etc/letsencrypt/live"))
                {
                    var file = Path.Combine(folder, "cert.pem");
                    if (!File.Exists(file)) continue;
                    using var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(file));
                    if (certificate.NotAfter < DateTime.Now) continue;
                    foreach (var name in certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames())) Add(name);
                }

            foreach (var folder in NginxFolders.Where(Directory.Exists))
                foreach (var file in Directory.GetFiles(folder))
                    foreach (Match line in ServerName().Matches(File.ReadAllText(file)))
                        foreach (var name in line.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) Add(name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            notes.Add($"Not all websites could be found. {e.Message}");
        }

        return [.. hosts];

        void Add(string name)
        {
            if (HostName().IsMatch(name)) hosts.Add(name.ToLowerInvariant());
        }
    }

    /// <summary>sudo hides where the person is connected from, but the shell that started it still knows.</summary>
    private static string? OperatorAddress()
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            for (var pid = Environment.ProcessId; pid > 1;)
            {
                var folder = string.Create(CultureInfo.InvariantCulture, $"/proc/{pid}");
                var connection = File.ReadAllText($"{folder}/environ").Split('\0').FirstOrDefault(v => v.StartsWith("SSH_CONNECTION=", StringComparison.Ordinal));
                if (connection?["SSH_CONNECTION=".Length..].Split(' ')[0] is { } address && System.Net.IPAddress.TryParse(address, out _)) return address;
                var parent = File.ReadLines($"{folder}/status").First(l => l.StartsWith("PPid:", StringComparison.Ordinal));
                pid = int.Parse(parent["PPid:".Length..], CultureInfo.InvariantCulture);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then it is not known.
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>> OllamaModelsAsync(CancellationToken cancellation)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            var answer = JsonNode.Parse(await http.GetStringAsync($"{OllamaUrl}/api/tags", cancellation));
            return (answer?["models"] as JsonArray ?? []).Select(m => m?["name"]?.ToString()).OfType<string>().ToList();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return [];
        }
    }

    [GeneratedRegex(@"^php[0-9.]*-fpm$")]
    private static partial Regex PhpFpm();

    [GeneratedRegex(@"^\s*server_name\s+([^;#]+);", RegexOptions.Multiline)]
    private static partial Regex ServerName();

    [GeneratedRegex(@"^(?!-)[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}$")]
    private static partial Regex HostName();
}
