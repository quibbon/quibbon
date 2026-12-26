using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using Guardkeep.Platform;

namespace Guardkeep.Actions;

public sealed class InstallSecurityUpdatesAction(AptPackages packages, FreeRunner runner) : IServerAction
{
    private const string Needrestart = "/usr/sbin/needrestart";

    public const string ActionName = "install_security_updates";

    public string Name => ActionName;
    public string Description => "Installs the security updates that wait, and no others. Services of the updated packages restart.";
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var updates = await packages.SecurityUpdatesAsync(cancellation);
        if (updates.Count == 0) throw new RejectedException("No security updates are waiting.");
        List<string> install = ["install", "--only-upgrade", .. updates.Select(u => u.Name)];
        var removed = (await packages.SimulateAsync(install, cancellation)).Split('\n').Where(l => l.StartsWith("Remv ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1]).ToList();
        if (removed.Count > 0) throw new RejectedException($"The updates would remove packages, which a person should decide: {string.Join(", ", removed)}.");

        var restarts = File.Exists(Needrestart);
        return new ActionPlan($"Install {updates.Count} security updates. Changed configuration files are kept.{(restarts ? " A minute later, the services that use them restart." : "")}\n{AptPackages.Describe(updates)}", async token =>
        {
            // needrestart would restart Guardkeep in the middle of this.
            var result = await runner.RunAsync("", [AptPackages.Program, "--yes", "--quiet", "-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold", "-o", "DPkg::Lock::Timeout=300", .. install],
                TimeSpan.FromMinutes(40), token, environment: ["DEBIAN_FRONTEND=noninteractive", "NEEDRESTART_SUSPEND=1"]);
            if (result.ExitCode != 0) throw new ActionFailedException($"apt-get ended with exit code {result.ExitCode}. {Tail(result.Combined)}");
            var left = await packages.SecurityUpdatesAsync(token);
            if (restarts) await runner.RunAsync("", ["systemd-run", "--quiet", "--on-active=60", Needrestart, "-q", "-r", "a"], TimeSpan.FromSeconds(30), token);
            return $"{updates.Count - left.Count} of {updates.Count} security updates are installed.{(File.Exists(Watches.RebootWatch.Flag) ? " The server needs a reboot for some of them." : "")}";
        });
    }

    private static string Tail(string text) => text.Length <= 1000 ? text : "…" + text[^1000..];
}

/// <summary>Reboots in the time window that the settings allow. The system itself keeps the appointment, so anybody can see and cancel it.</summary>
public sealed class RebootServerAction(RebootSettings settings, IProcessRunner runner, TimeProvider clock) : IServerAction
{
    /// <summary>A server needs a while to come back, and then for its services.</summary>
    private static readonly TimeSpan ComesBack = TimeSpan.FromMinutes(10);

    public string Name => "reboot_server";
    public string Description => $"Reboots the server between {settings.From} and {settings.To}, server time. Everything on it is away for some minutes.";
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        DateTimeOffset? at = null;
        return Task.FromResult(new ActionPlan($"Reboot this server between {settings.From} and {settings.To}, server time. Inside that time, one minute after the approval, and otherwise at the next {settings.From}. Afterwards Guardkeep tells whether everything runs again.", async token =>
        {
            var now = clock.GetLocalNow();
            var minutes = MinutesUntil(TimeOnly.Parse(settings.From, CultureInfo.InvariantCulture), TimeOnly.Parse(settings.To, CultureInfo.InvariantCulture), now);
            var result = OperatingSystem.IsWindows()
                ? await runner.RunAsync("shutdown", ["/r", "/t", (minutes * 60).ToString(CultureInfo.InvariantCulture), "/d", "p:2:17", "/c", "Approved in Guardkeep"], TimeSpan.FromSeconds(30), token)
                : await runner.RunAsync("shutdown", ["-r", $"+{minutes}", "Approved in Guardkeep"], TimeSpan.FromSeconds(30), token);
            if (result.ExitCode != 0) throw new ActionFailedException($"The reboot could not be scheduled: {result.Combined}");
            at = now.AddMinutes(minutes);
            return $"The server reboots at {at:yyyy-MM-dd HH:mm}, server time. To cancel it, run \"{(OperatingSystem.IsWindows() ? "shutdown /a" : "sudo shutdown -c")}\" on the server.";
        }) { DoneAt = () => at + ComesBack });
    }

    internal static int MinutesUntil(TimeOnly from, TimeOnly to, DateTimeOffset now)
    {
        var time = TimeOnly.FromDateTime(now.DateTime);
        // Also right for a window around midnight.
        return time.IsBetween(from, to) ? 1 : Math.Max(1, (int)Math.Ceiling((from - time).TotalMinutes));
    }
}

/// <summary>Ends one process that a check showed. Processes that the server or the way into it depends on are refused.</summary>
public sealed class EndProcessAction : IServerAction
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly string[] Needed =
    [
        "init", "systemd", "dbus-daemon", "dbus-broker", "dbus-broker-launch", "dbus-broker-lau", "sshd", "sshd-session", "login", "agetty", "dockerd", "containerd", "containerd-shim", "containerd-shim-runc-v2", "NetworkManager", "tailscaled", "guardkeep",
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "fontdrvhost", "dwm", "Memory Compression",
    ];

    public string Name => "end_process";
    public string Description => "Ends one process that uses too much CPU or memory, or holds a port that a listed service needs, when no listed service or container belongs to it. What it did not save is lost.";
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new("pid", "The process id, as the check processes or ports showed it")];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var pid = arguments.Number("pid", 0, 2, int.MaxValue);
        if (!context.Evidence.Any(e => e.Contains($"(pid {pid})", StringComparison.Ordinal))) throw new RejectedException($"No check showed a process {pid}. Use the check processes or ports first.");
        using var process = Find(pid) ?? throw new RejectedException($"There is no process {pid} any more.");
        try
        {
            var name = process.ProcessName;
            if (pid == Environment.ProcessId || Needed.Contains(name) || name.StartsWith("systemd-", StringComparison.Ordinal)) throw new RejectedException($"{name} is needed by the server, so it is not ended.");
            // The time tells it from another process that gets the same id later.
            var started = process.StartTime;
            // Threads of the kernel have no program.
            var program = OperatingSystem.IsLinux() ? new FileInfo($"/proc/{pid}/exe").LinkTarget ?? throw new RejectedException($"{name} belongs to the kernel, so it is not ended.") : name;
            return Task.FromResult(new ActionPlan($"End the process {name} (pid {pid}), started {started:yyyy-MM-dd HH:mm:ss}, program {program}. It is asked to stop, and after {Patience.TotalSeconds:0} seconds it is killed.", token => EndAsync(pid, name, started, token)));
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            throw new RejectedException($"The process {pid} cannot be read: {e.Message}");
        }
    }

    private static async Task<string> EndAsync(int pid, string name, DateTime started, CancellationToken cancellation)
    {
        using var process = Find(pid);
        try
        {
            if (process is null || process.StartTime != started) return $"{name} had already ended.";
            if (!OperatingSystem.IsWindows() && SysCall.Kill(pid, SysCall.Terminate) == 0)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                limit.CancelAfter(Patience);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (process.HasExited) return $"{name} has ended.";
            }

            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(Patience, CancellationToken.None);
            return $"{name} was killed.";
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or TimeoutException)
        {
            throw new ActionFailedException($"{name} could not be ended: {e.Message}");
        }
    }

    private static Process? Find(int pid)
    {
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

internal static partial class SysCall
{
    public const int Terminate = 15;

    [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    public static partial int Kill(int pid, int signal);
}

/// <summary>Starts a backup job that the settings name, and makes sure that it left a new file.</summary>
public sealed class RunBackupAction(Settings settings, FreeRunner runner, TimeProvider clock) : IServerAction
{
    public static IReadOnlyList<BackupSettings> Choices(Settings settings) => settings.Monitor.Backups.Where(b => b.Run.Count > 0).ToList();

    public string Name => "run_backup";
    public bool IsOffered => Choices(settings).Count > 0;
    public string Description => "Runs a backup now, and checks that it left new files.";
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("backup", "Which backup", Choices(settings).Select(b => b.Name).ToList())];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var backup = Choices(settings).First(b => b.Name == arguments["backup"]);
        return Task.FromResult(new ActionPlan($"Run the backup {backup.Name}{(backup.RunAs.Length > 0 ? $" as {backup.RunAs}" : "")}: {CustomCommandAction.Describe(backup.Run)}", async token =>
        {
            // Some file systems keep only full seconds.
            var started = clock.GetUtcNow().UtcDateTime.AddSeconds(-2);
            var result = await runner.RunAsync(backup.RunAs, backup.Run, TimeSpan.FromMinutes(backup.TimeoutMinutes), token);
            if (result.ExitCode != 0) throw new ActionFailedException($"The backup ended with exit code {result.ExitCode}. {Text.Truncate(result.Combined, 800)}");
            var files = new DirectoryInfo(backup.Path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = backup.Recursive }).Where(f => f.LastWriteTimeUtc >= started).ToList();
            foreach (var pattern in backup.Files.Count > 0 ? backup.Files : ["*"])
                if (!files.Any(f => f.Length > 0 && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, f.Name))) throw new ActionFailedException($"The backup ended without an error, but there is no new file {pattern} in {backup.Path}.");
            return $"The backup is done: {string.Join(", ", files.Take(10).Select(f => $"{f.Name}, {Text.Size(f.Length)}"))}.";
        }));
    }
}

/// <summary>Empties the log that Docker keeps of a container.</summary>
public sealed class TrimContainerLogAction(Settings settings, DockerClient docker) : IServerAction
{
    private const long Least = 10L << 20;

    public static IReadOnlyList<string> Choices(Settings settings) => settings.Monitor.Services.Where(s => ServiceNames.IsContainer(s) && !settings.Monitor.IsAddedService(s)).ToList();

    public string Name => "trim_container_log";
    public string Description => "Frees disk space by emptying the log that Docker keeps of a container. What is in it is lost. The container keeps running.";
    public bool IsOffered => Choices(settings).Count > 0;
    public bool AlwaysAsks => true;
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("container", "The container", Choices(settings))];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var name = ServiceNames.Plain(arguments["container"]);
        var container = await docker.InspectAsync(name, cancellation) ?? throw new RejectedException($"There is no container {name}.");
        // The files of other drivers have a format that cannot be cut.
        if (container["HostConfig"]?["LogConfig"]?["Type"]?.ToString() is not "json-file" || container["LogPath"]?.ToString() is not { Length: > 0 } path) throw new RejectedException($"The log of {name} is not in a file that can be emptied.");
        var size = new FileInfo(path) is { Exists: true } file ? file.Length : throw new RejectedException($"The log of {name} cannot be found.");
        // It would free nothing worth it, and it often holds the cause of a problem.
        if (size < Least) throw new RejectedException($"The log of {name} only has {Text.Size(size)}, so emptying it frees nothing worth losing it.");
        return new ActionPlan($"Empty the log of the container {name}, {path}. What is in it is lost.", token => Task.Run(() =>
        {
            using var log = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var freed = log.Length;
            log.SetLength(0);
            return $"The log of {name} is empty. That freed {Text.Size(freed)}.";
        }, token)) { Estimate = $"{Text.Size(size)}, when this was proposed." };
    }
}

/// <summary>Renews the certificate of a website with certbot, and has the web server take it.</summary>
public sealed class RenewCertificateAction(Settings settings, FreeRunner runner, ServiceReloader reloader, string live = "/etc/letsencrypt/live") : IServerAction
{
    public static readonly string? Certbot = OperatingSystem.IsLinux() ? new[] { "/usr/bin/certbot", "/snap/bin/certbot", "/usr/local/bin/certbot" }.FirstOrDefault(File.Exists) : null;

    public static IReadOnlyList<WebsiteSettings> Choices(Settings settings) => settings.Monitor.Websites.Where(w => w.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)).ToList();

    public string Name => "renew_certificate";
    public string Description => "Renews the certificate of a website with certbot, if it is due, and has the web server use it.";
    public bool IsOffered => Choices(settings).Count > 0;
    public bool AlwaysAsksFor(IReadOnlyDictionary<string, string> arguments) => settings.Monitor.IsAddedWebsite(arguments.GetValueOrDefault("website", ""));
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("website", "The website", Choices(settings).Select(w => w.Name).ToList())];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var site = Choices(settings).First(w => w.Name == arguments["website"]);
        var host = new Uri(site.Url).IdnHost;
        var (name, until) = Find(host) ?? throw new RejectedException($"certbot has no certificate for {host}.");
        var server = site.Service.Length > 0 && ServiceReloader.CanReload(site.Service) ? site.Service : null;
        return Task.FromResult(new ActionPlan($"Renew the certificate {name} of {host} with certbot, if it is due{(server is null ? "" : $", then reload the {ServiceNames.Describe(server)}")}.", async token =>
        {
            var result = await runner.RunAsync("", [Certbot!, "renew", "--non-interactive", "--cert-name", name], TimeSpan.FromMinutes(10), token);
            if (result.ExitCode != 0) throw new ActionFailedException($"certbot ended with exit code {result.ExitCode}. {Text.Truncate(result.Combined, 1000)}");
            var now = Find(host)?.Until ?? until;
            if (server is not null)
            {
                await reloader.TestAsync(server, token);
                await reloader.ReloadAsync(server, token);
            }

            return $"{(now > until ? "The certificate was renewed" : "certbot saw no need to renew the certificate")}. It is valid until {now:yyyy-MM-dd}.{(server is null ? " Reload the web server if it does not take it by itself." : $" {ServiceNames.Plain(server)} uses it.")}";
        }) { Estimate = $"Now it is valid until {until:yyyy-MM-dd}." });
    }

    /// <summary>The certificate of certbot that covers the host and is valid longest.</summary>
    internal (string Name, DateTime Until)? Find(string host)
    {
        var all = new List<(string Name, DateTime Until)>();
        foreach (var folder in Directory.Exists(live) ? Directory.GetDirectories(live) : [])
        {
            var file = Path.Combine(folder, "cert.pem");
            if (!File.Exists(file)) continue;
            using var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(file));
            if (certificate.MatchesHostname(host)) all.Add((Path.GetFileName(folder), certificate.NotAfter));
        }

        return all.Count == 0 ? null : all.MaxBy(c => c.Until);
    }
}
