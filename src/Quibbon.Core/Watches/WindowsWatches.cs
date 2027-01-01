using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Quibbon.Metrics;
using Quibbon.Platform;
using static Quibbon.Platform.WindowsShell;

namespace Quibbon.Watches;

/// <summary>Since when something is there, in a file, because a server restarts more often than that.</summary>
internal sealed class SinceWhen(string path, TimeProvider clock)
{
    /// <returns>For each of them, when it was first seen.</returns>
    public Dictionary<string, DateTimeOffset> Of(IEnumerable<string> names)
    {
        var (now, before) = (clock.GetUtcNow(), Load());
        var since = names.Distinct().ToDictionary(n => n, n => before.GetValueOrDefault(n, now));
        if (since.Count != before.Count || since.Keys.Any(n => !before.ContainsKey(n))) AtomicFile.Write(path, JsonSerializer.Serialize(since));
        return since;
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

/// <summary>Security updates of Windows that nobody installs.</summary>
public sealed class WindowsUpdatesWatch(SystemSettings settings, WindowsUpdates updates, string path, TimeProvider clock) : IWatch
{
    private readonly SinceWhen _since = new(path, clock);

    public string Id => "updates";

    /// <summary>Windows asks its servers each time, and takes up to a minute.</summary>
    public TimeSpan Every => TimeSpan.FromHours(6);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var waiting = await updates.WaitingAsync(cancellation);
        var since = _since.Of(waiting.Select(u => u.Id));
        var late = waiting.Where(u => (clock.GetUtcNow() - since[u.Id]).TotalDays >= settings.SecurityUpdateDays).ToList();
        return new WatchReading(
            late.Count == 0 ? [] : [new Finding("", "Security updates are not installed", string.Create(CultureInfo.InvariantCulture, $"{late.Count} security updates wait for {settings.SecurityUpdateDays:0.#} days or longer:\n{WindowsUpdates.Describe(late)}"))],
            [waiting.Count == 0 ? "Security updates: none waiting" : $"Security updates: {waiting.Count} waiting: {Text.OneLine(string.Join(", ", waiting.Select(u => u.Title)), 300)}"]);
    }
}

/// <summary>Windows notes in its registry when an update needs a reboot to take effect.</summary>
/// <param name="reasons">For tests.</param>
public sealed class WindowsRebootWatch(SystemSettings settings, string path, TimeProvider clock, Func<IReadOnlyList<string>>? reasons = null) : IWatch
{
    private readonly SinceWhen _since = new(path, clock);

    public string Id => "reboot";
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    /// <summary>A renamed file alone is no reason: programs leave those behind all the time.</summary>
    public static IReadOnlyList<string> Reasons()
    {
        if (!OperatingSystem.IsWindows()) return [];
        const string Root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\";
        var found = new List<string>();
        foreach (var (name, place) in new[] { ("an update of Windows", @"WindowsUpdate\Auto Update\RebootRequired"), ("a changed part of Windows", @"Component Based Servicing\RebootPending") })
            using (var key = Registry.LocalMachine.OpenSubKey(Root + place))
                if (key is not null) found.Add(name);
        return found;
    }

    public Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var why = (reasons ?? Reasons)();
        // One more reason does not start the time again.
        var since = _since.Of(why.Count > 0 ? ["reboot"] : []);
        if (why.Count == 0) return Task.FromResult(new WatchReading([], []));
        var days = (clock.GetUtcNow() - since["reboot"]).TotalDays;
        var line = string.Create(CultureInfo.InvariantCulture, $"A reboot is needed since {days:0.#} days, because of {string.Join(" and ", why)}");
        return Task.FromResult(new WatchReading(days < settings.RebootDays ? [] : [new Finding("", "The server needs a reboot", $"{line}. Until then, the old versions keep running.")], [line]));
    }
}

/// <param name="Name">The name of a service, or <c>task:</c> and the path of a scheduled task.</param>
public sealed record FailedOnWindows(string Name, string Title, string Why);

/// <summary>Services that should run and ended with an error, and scheduled tasks whose last run failed.</summary>
public sealed class WindowsFailures(WindowsShell shell)
{
    public const string Task = "task:";

    private const string Script = """
        $services = @(Get-CimInstance Win32_Service -Filter "State='Stopped' AND StartMode='Auto' AND ExitCode<>0" | ForEach-Object { @{ name = $_.Name; title = $_.DisplayName; code = $_.ExitCode; own = $_.ServiceSpecificExitCode } })
        $tasks = @(Get-ScheduledTask | Where-Object { "$($_.State)" -ne 'Disabled' -and $_.TaskPath -notlike '\Microsoft\*' } | ForEach-Object {
            $info = $_ | Get-ScheduledTaskInfo -ErrorAction SilentlyContinue
            if ($info -and $info.LastTaskResult -ne 0 -and $info.LastRunTime) { @{ name = $_.TaskPath + $_.TaskName; code = [int64]$info.LastTaskResult; at = $info.LastRunTime.ToUniversalTime().ToString('o') } } })
        @{ services = $services; tasks = $tasks }
        """;

    /// <summary>They end with an error on healthy servers too, or update a program in their own time.</summary>
    private static readonly string[] Normal = ["MapsBroker", "sppsvc", "edgeupdate", "gupdate", "GoogleUpdater", @"task:\GoogleUpdate", @"task:\MicrosoftEdgeUpdate", @"task:\OneDrive ", @"task:\Git for Windows Updater", @"task:\Mozilla\"];

    /// <summary>1077: nobody has started it since the server started.</summary>
    private const int NeverStarted = 1077, HasOwnCode = 1066;

    /// <exception cref="ProcessFailedException">Windows did not answer.</exception>
    public async Task<IReadOnlyList<FailedOnWindows>> ListAsync(CancellationToken cancellation) => Read(await shell.AskAsync(Script, TimeSpan.FromSeconds(60), cancellation));

    internal static IReadOnlyList<FailedOnWindows> Read(JsonNode answer)
    {
        var services = ListOf(answer, "services").Where(s => NumberOf(s, "code") is not (0 or NeverStarted)).Select(s =>
        {
            var code = NumberOf(s, "code") is HasOwnCode ? NumberOf(s, "own") : NumberOf(s, "code");
            return new FailedOnWindows(TextOf(s, "name"), $"The service {TextOf(s, "name")} failed", string.Create(CultureInfo.InvariantCulture, $"{TextOf(s, "title")} should start by itself, but it is stopped and ended with code {code}."));
        });
        // 0x41300 to 0x41308 only say that a task is ready, runs, or was never due. 0x800710E0 and 0x8004131F: it was not the time for it.
        var tasks = ListOf(answer, "tasks").Where(t => (uint)NumberOf(t, "code") is not (0 or (>= 0x41300 and <= 0x41308) or 0x800710E0 or 0x8004131F)).Select(t =>
            new FailedOnWindows(Task + TextOf(t, "name"), $"The scheduled task {TextOf(t, "name").TrimStart('\\')} failed", string.Create(CultureInfo.InvariantCulture, $"Its last run, {TextOf(t, "at")}, ended with code {(uint)NumberOf(t, "code")} (0x{(uint)NumberOf(t, "code"):X}).")));
        return services.Concat(tasks).Where(f => !Normal.Any(n => f.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase))).ToList();
    }
}

/// <summary>The same as <see cref="FailedUnitsWatch"/>, for Windows.</summary>
public sealed class WindowsFailuresWatch(Settings settings, WindowsFailures failures) : IWatch
{
    public string Id => "failed";
    public TimeSpan Every => TimeSpan.FromMinutes(5);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        // Those that are listed have a rule of their own.
        var known = settings.Monitor.Services.Concat(settings.Monitor.System.IgnoreUnits).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failed = (await failures.ListAsync(cancellation)).Where(f => !known.Contains(f.Name)).ToList();
        return new WatchReading(
            failed.Select(f => new Finding(f.Name, f.Title, $"{f.Why} If it does not matter on this server, add \"{f.Name.Replace(@"\", @"\\", StringComparison.Ordinal)}\" to monitor.system.ignoreUnits.")).ToList(),
            failed.Count == 0 ? [] : [$"Failed services and tasks: {string.Join(", ", failed.Select(f => f.Name))}"]);
    }
}

/// <summary>What runs out less often than space and memory, but as badly.</summary>
public sealed class WindowsResourcesWatch(SystemSettings settings, IProcessRunner runner) : IWatch
{
    /// <summary>A database takes most of the memory on purpose, so a lower limit would only be noise.</summary>
    private const double LeastLimit = 90;

    public string Id => "resources";
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var (findings, lines) = (new List<Finding>(), new List<string>());
        if (OperatingSystem.IsWindows() && settings.SwapPercent > 0 && WindowsNative.Committed() is (> 0 and var limit, var used))
        {
            var percent = 100.0 * used / limit;
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Promised memory: {percent:0}% of {Text.Size(limit)}, page file included"));
            if (percent > Math.Max(settings.SwapPercent, LeastLimit))
                findings.Add(new Finding("swap", "Memory and page file are almost used up", string.Create(CultureInfo.InvariantCulture, $"Windows has promised {percent:0}% of its memory and page file to programs. At 100%, programs get no more memory and may crash, although some memory looks free. Look for a program that takes ever more, or make the page file larger."), 30));
        }

        if (settings.Clock)
        {
            var clock = await runner.RunAsync("w32tm", ["/query", "/status"], TimeSpan.FromSeconds(10), cancellation);
            // Where the service of the clock does not run, it starts by itself from time to time. That says nothing.
            if (clock.ExitCode == 0 && IsNotSynchronized(clock.Output)) findings.Add(new Finding("clock", "The clock is not synchronized", "Windows says that no time server sets the clock. A wrong clock breaks certificates, logins and scheduled jobs.", 120));
        }

        return new WatchReading(findings, lines);
    }

    /// <summary>The words are in the language of Windows, but the first line always has the number of the leap indicator, and 3 means "not synchronized".</summary>
    internal static bool IsNotSynchronized(string status) => status.Split('\n')[0].Split(':', 2) is [_, var value] && value.TrimStart().StartsWith('3');
}

/// <summary>What Windows knows about the health of its disks, and of the volumes that it builds from several.</summary>
public sealed class WindowsDiskHealthWatch(WindowsShell shell) : IWatch
{
    private const string Script = """
        $space = 'root/Microsoft/Windows/Storage'
        $disks = @(Get-CimInstance -Namespace $space MSFT_PhysicalDisk | ForEach-Object {
            $more = $null; try { $more = Get-CimAssociatedInstance -InputObject $_ -ResultClassName MSFT_StorageReliabilityCounter -ErrorAction Stop } catch { }
            @{ name = "$($_.FriendlyName)"; number = "$($_.DeviceId)"; health = $_.HealthStatus; status = @($_.OperationalStatus); wear = $more.Wear; errors = $more.ReadErrorsUncorrected } })
        $volumes = @(Get-CimInstance -Namespace $space MSFT_VirtualDisk -ErrorAction SilentlyContinue | ForEach-Object { @{ name = "$($_.FriendlyName)"; health = $_.HealthStatus } })
        @{ disks = $disks; volumes = $volumes }
        """;

    public string Id => "disk-health";
    public TimeSpan Every => TimeSpan.FromHours(6);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation) => Read(await shell.AskAsync(Script, TimeSpan.FromSeconds(60), cancellation));

    internal static WatchReading Read(JsonNode answer)
    {
        var (findings, lines) = (new List<Finding>(), new List<string>());
        foreach (var disk in ListOf(answer, "disks"))
        {
            var (name, number, warnings) = (TextOf(disk, "name"), TextOf(disk, "number"), new List<string>());
            // 5 is the state in which Windows does not know it.
            if (NumberOf(disk, "health") is 1) warnings.Add("Windows warns about it");
            if (NumberOf(disk, "health") is 2) warnings.Add("Windows says that it is not healthy");
            if (ListOf(disk, "status").Any(s => s.ToString() == "5")) warnings.Add("it predicts its own failure");
            if (NumberOf(disk, "wear") is >= 90 and <= 100 and var wear) warnings.Add($"{wear}% of its expected life is used");
            if (NumberOf(disk, "errors") is > 0 and var errors) warnings.Add($"{errors} errors that could not be corrected");
            lines.Add($"Disk health {number} ({name}): {(warnings.Count == 0 ? "good" : string.Join(", ", warnings))}");
            if (warnings.Count > 0) findings.Add(new Finding(number, $"Disk {number} may be about to fail", $"{name}: {string.Join(", ", warnings)}. Check that there is a fresh backup, and plan to replace it."));
        }

        foreach (var volume in ListOf(answer, "volumes").Where(v => NumberOf(v, "health") is 1 or 2))
            findings.Add(new Finding($"volume-{TextOf(volume, "name")}", $"The storage {TextOf(volume, "name")} has lost a part", "It is built from several disks, and one of them is missing or damaged. If another one fails, its data may be lost."));
        return new WatchReading(findings, lines);
    }
}
