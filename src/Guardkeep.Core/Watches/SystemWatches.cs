using System.Globalization;
using System.Text.Json;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>Security updates that nobody installs. Only for systems with apt.</summary>
/// <param name="path">Keeps since when each one waits, because a server restarts more often than that.</param>
public sealed class UpdatesWatch(SystemSettings settings, AptPackages packages, string path, TimeProvider clock) : IWatch
{
    public string Id => "updates";
    public TimeSpan Every => TimeSpan.FromHours(1);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var waiting = await packages.SecurityUpdatesAsync(cancellation);
        var now = clock.GetUtcNow();
        var before = Load();
        var since = waiting.DistinctBy(p => p.Name).ToDictionary(p => p.Name, p => before.GetValueOrDefault(p.Name, now));
        if (since.Count != before.Count || since.Keys.Any(n => !before.ContainsKey(n))) AtomicFile.Write(path, JsonSerializer.Serialize(since));

        var late = waiting.Where(p => (now - since[p.Name]).TotalDays >= settings.SecurityUpdateDays).ToList();
        return new WatchReading(
            late.Count == 0 ? [] : [new Finding("", "Security updates are not installed", string.Create(CultureInfo.InvariantCulture, $"{late.Count} security updates wait for {settings.SecurityUpdateDays:0.#} days or longer:\n{AptPackages.Describe(late)}"))],
            [waiting.Count == 0 ? "Security updates: none waiting" : $"Security updates: {waiting.Count} waiting: {Text.OneLine(string.Join(", ", since.Keys), 300)}"]);
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>Debian and Ubuntu leave a file when an update needs a reboot to take effect.</summary>
public sealed class RebootWatch(SystemSettings settings, IProcessRunner runner, TimeProvider clock, string flag = RebootWatch.Flag) : IWatch
{
    public const string Flag = "/var/run/reboot-required";

    public string Id => "reboot";
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        if (!File.Exists(flag)) return new WatchReading([], []);
        // Every update that needs a reboot writes the file again, but it stays the same file until the server starts again.
        // .NET does not know when a file was made on Linux, but stat does: seconds since 1970, or 0 where the file system does not keep it.
        var made = await runner.RunAsync("stat", ["-c", "%W", flag], TimeSpan.FromSeconds(10), cancellation);
        var since = made.ExitCode == 0 && long.TryParse(made.Output.Trim(), CultureInfo.InvariantCulture, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : DateTimeOffset.UnixEpoch;
        DateTimeOffset written = File.GetLastWriteTimeUtc(flag);
        var days = (clock.GetUtcNow() - (since > DateTimeOffset.UnixEpoch && since < written ? since : written)).TotalDays;
        var names = File.Exists(flag + ".pkgs") ? File.ReadLines(flag + ".pkgs").Distinct().ToList() : [];
        // Every new kernel adds its name, and the last one is the one that would start.
        var packages = string.Join(", ", names.Count > 4 ? [.. names.Take(2), $"{names.Count - 3} more", names[^1]] : names);
        var line = string.Create(CultureInfo.InvariantCulture, $"A reboot is needed since {days:0.#} days{(packages.Length > 0 ? $", because of {packages}" : "")}");
        return new WatchReading(days < settings.RebootDays ? [] : [new Finding("", "The server needs a reboot", $"{line}. Until then, the old versions keep running.")], [line]);
    }
}

/// <summary>Services and scheduled jobs of systemd that failed, also those that nobody listed.</summary>
public sealed class FailedUnitsWatch(Settings settings, IProcessRunner runner) : IWatch
{
    public static bool HasSystemd => Directory.Exists("/run/systemd/system");

    public string Id => "failed";
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public static async Task<IReadOnlyList<string>> ListAsync(IProcessRunner runner, CancellationToken cancellation) =>
        (await runner.RunAsync("systemctl", ["list-units", "--failed", "--no-legend", "--plain", "--full"], TimeSpan.FromSeconds(10), cancellation)).Output
        .Split('\n').Select(l => l.TrimStart('●', ' ').Split(' ')[0].Trim()).Where(u => u.Contains('.', StringComparison.Ordinal)).ToList();

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        // Those that are listed have a rule of their own.
        var known = settings.Monitor.Services.Select(s => s + ".service").Concat(settings.Monitor.System.IgnoreUnits).SelectMany(u => new[] { u, u + ".service" }).ToHashSet(StringComparer.Ordinal);
        var failed = (await ListAsync(runner, cancellation)).Where(u => !known.Contains(u)).ToList();
        return new WatchReading(
            failed.Select(u => new Finding(u, $"{u} failed", $"systemd reports {u} as failed. If it does not matter on this server, add it to monitor.system.ignoreUnits.", 2)).ToList(),
            failed.Count == 0 ? [] : [$"Failed units: {string.Join(", ", failed)}"]);
    }
}

/// <summary>What runs out less often than space and memory, but as badly.</summary>
public sealed class ResourcesWatch(SystemSettings settings, IProcessRunner runner) : IWatch
{
    public string Id => "resources";
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var (findings, lines) = (new List<Finding>(), new List<string>());
        if (settings.InodePercent > 0)
            foreach (var (disk, used) in ParseInodes((await runner.RunAsync("df", ["--local", "--output=target,ipcent", "-x", "tmpfs", "-x", "devtmpfs", "-x", "squashfs", "-x", "overlay", "-x", "efivarfs"], TimeSpan.FromSeconds(10), cancellation)).Output).Where(d => d.Used > settings.InodePercent))
                findings.Add(new Finding($"inodes:{disk}", $"Disk {disk} has too many files", $"{used}% of the inodes of {disk} are used. When they run out, no file can be created, although space is left. Look for a folder with very many small files."));

        if (settings.SwapPercent > 0 && SwapUsed(File.ReadLines("/proc/meminfo")) is { } swap)
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Swap: {swap:0}% used"));
            if (swap > settings.SwapPercent) findings.Add(new Finding("swap", "Swap space is almost full", string.Create(CultureInfo.InvariantCulture, $"{swap:0}% of the swap space is used; the limit is {settings.SwapPercent:0}%."), 30));
        }

        if (settings.Clock && FailedUnitsWatch.HasSystemd)
        {
            var synchronized = await runner.RunAsync("timedatectl", ["show", "--property=NTPSynchronized", "--value"], TimeSpan.FromSeconds(10), cancellation);
            if (synchronized is { ExitCode: 0, Output: "no" }) findings.Add(new Finding("clock", "The clock is not synchronized", "timedatectl says that no time server sets the clock. A wrong clock breaks certificates, logins and scheduled jobs.", 120));
        }

        return new WatchReading(findings, lines);
    }

    internal static IEnumerable<(string Disk, int Used)> ParseInodes(string output)
    {
        foreach (var line in output.Split('\n').Skip(1))
        {
            // A file system without inodes shows a dash.
            var end = line.TrimEnd().LastIndexOf(' ');
            if (end > 0 && int.TryParse(line.TrimEnd()[(end + 1)..].TrimEnd('%'), out var used)) yield return (line[..end].Trim(), used);
        }
    }

    internal static double? SwapUsed(IEnumerable<string> meminfo)
    {
        var values = meminfo.Select(l => l.Split([':', ' '], StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length > 1 && p[0] is "SwapTotal" or "SwapFree")
            .ToDictionary(p => p[0], p => double.Parse(p[1], CultureInfo.InvariantCulture));
        return values.GetValueOrDefault("SwapTotal") is > 0 and var total ? 100 * (total - values.GetValueOrDefault("SwapFree")) / total : null;
    }
}
