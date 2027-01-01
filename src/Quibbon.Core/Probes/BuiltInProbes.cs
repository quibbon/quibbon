using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Metrics;
using Quibbon.Platform;

namespace Quibbon.Probes;

public sealed class OverviewProbe(Collector collector) : IProbe
{
    public string Name => "overview";
    public string Description => "Current CPU, memory, disks, network, monitored services and websites, backups, certificates and what else is watched.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) => Describe(await collector.CollectAsync(cancellation));

    public static string Describe(Snapshot snapshot)
    {
        var text = new StringBuilder();
        var machine = snapshot.Machine;
        text.AppendLine(CultureInfo.InvariantCulture, $"Time: {snapshot.At:u}");
        text.AppendLine(CultureInfo.InvariantCulture, $"CPU: {machine.CpuPercent:0.#}% of {Environment.ProcessorCount} cores");
        text.AppendLine(CultureInfo.InvariantCulture, $"Memory: {machine.MemoryPercent:0.#}% used, {Text.Size(machine.MemoryAvailableBytes)} of {Text.Size(machine.MemoryTotalBytes)} available");
        foreach (var disk in machine.Disks) text.AppendLine(CultureInfo.InvariantCulture, $"Disk {disk.Name}: {disk.UsedPercent:0.#}% used, {Text.Size(disk.FreeBytes)} of {Text.Size(disk.TotalBytes)} free{(snapshot.Forecasts.FirstOrDefault(f => f.Name == disk.Name) is { } forecast ? $", {forecast.Describe()}" : "")}");
        foreach (var service in snapshot.Services) text.AppendLine(CultureInfo.InvariantCulture, $"{(ServiceNames.IsContainer(service.Name) ? "Container" : "Service")} {ServiceNames.Plain(service.Name)}: {service.State}");
        foreach (var site in snapshot.Websites) text.AppendLine(CultureInfo.InvariantCulture, $"Website {site.Name} ({site.Url}): {(site.Up ? "up" : "DOWN")}, status {site.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}, {site.LatencyMs} ms {site.Error}");
        foreach (var watch in snapshot.Watches ?? [])
        {
            foreach (var line in watch.Lines) text.AppendLine(Text.OneLine(line, 400));
            foreach (var finding in watch.Findings) text.AppendLine(CultureInfo.InvariantCulture, $"Needs attention: {finding.Title}");
            if (watch.Problem is { } problem) text.AppendLine(CultureInfo.InvariantCulture, $"Could not be read: {watch.Id}: {problem}");
        }

        return text.ToString();
    }
}

public sealed class ProcessesProbe : IProbe
{
    public string Name => "processes";
    public string Description => "The processes that use the most memory and CPU.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var before = Read();
        await Task.Delay(TimeSpan.FromSeconds(1), cancellation);
        var after = Read();

        var rows = after.Select(p => (p.Value.Name, Id: p.Key, p.Value.Memory, Cpu: before.TryGetValue(p.Key, out var old) ? Math.Max(0, (p.Value.Cpu - old.Cpu).TotalSeconds * 100) : 0)).ToList();
        var text = new StringBuilder("By memory:\n");
        foreach (var row in rows.OrderByDescending(r => r.Memory).Take(10)) text.AppendLine(CultureInfo.InvariantCulture, $"{row.Name} (pid {row.Id}): {Text.Size(row.Memory)}");
        text.AppendLine("By CPU (100% is one core):");
        foreach (var row in rows.Where(r => r.Cpu >= 0.5).OrderByDescending(r => r.Cpu).Take(10)) text.AppendLine(CultureInfo.InvariantCulture, $"{row.Name} (pid {row.Id}): {row.Cpu:0.#}%");
        return text.ToString();
    }

    private static Dictionary<int, (string Name, long Memory, TimeSpan Cpu)> Read()
    {
        var result = new Dictionary<int, (string, long, TimeSpan)>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    result[process.Id] = (process.ProcessName, process.WorkingSet64, process.TotalProcessorTime);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Ended meanwhile, or protected.
                }
            }
        }

        return result;
    }
}

public sealed class ServiceProbe(Settings settings, IServiceManager services, IProcessRunner runner) : IProbe
{
    public string Name => "service";
    public string Description => "The state of one service or container and its latest log messages.";
    public bool IsOffered => settings.Monitor.Services.Count > 0;
    public IReadOnlyList<Parameter> Parameters => [new("service", "The service", settings.Monitor.Services)];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var service = arguments["service"];
        var description = await services.DescribeAsync(service, cancellation);
        if (ServiceNames.IsContainer(service)) return description;
        if (OperatingSystem.IsWindows()) return $"{description}\n\n{await WindowsEvents.OfServiceAsync(new WindowsShell(runner), service, cancellation)}";
        var journal = await runner.RunAsync("journalctl", ["--no-pager", "--lines=60", "--output=short-iso", $"--unit={service}"], TimeSpan.FromSeconds(15), cancellation);
        return $"{description}\n\nJournal:\n{journal.Combined}";
    }
}

public sealed class SystemLogProbe(IProcessRunner runner) : IProbe
{
    public string Name => "system_log";
    public string Description => "The latest warnings and errors in the system log (the journal, or the Windows System and Application event logs).";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var timeout = TimeSpan.FromSeconds(20);
        if (!OperatingSystem.IsWindows())
            return (await runner.RunAsync("journalctl", ["--no-pager", "--lines=80", "--priority=warning", "--output=short-iso"], timeout, cancellation)).Combined;

        var text = new StringBuilder();
        foreach (var log in new[] { "System", "Application" })
        {
            var result = await runner.RunAsync("wevtutil", ["qe", log, "/q:*[System[(Level=1 or Level=2 or Level=3)]]", "/c:15", "/rd:true", "/f:text"], timeout, cancellation);
            text.AppendLine(CultureInfo.InvariantCulture, $"== {log}").AppendLine(Text.Truncate(result.Combined, ProbeCatalog.MaxOutput / 2 - 100));
        }

        return text.ToString();
    }
}

public sealed class LogProbe(Settings settings, LogReader logs) : IProbe
{
    public string Name => "read_log";
    public bool IsOffered => settings.Diagnostics.Logs.Count > 0;
    public string Description => "The last lines of a log file, optionally only lines that contain a text.";

    public IReadOnlyList<Parameter> Parameters =>
    [
        new("log", "The log", settings.Diagnostics.Logs.Select(l => l.Name).ToList()),
        new("lines", "How many lines, 1 to 200 (default 60)", Required: false),
        new("contains", "Only lines that contain this text, ignoring case", Required: false),
    ];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var count = arguments.Number("lines", 60, 1, 200);
        var filter = arguments.Optional("contains");
        IEnumerable<string> lines = await logs.ReadAsync(settings.Diagnostics.Logs.First(l => l.Name == arguments["log"]).Path, cancellation);
        if (filter is not null) lines = lines.Where(l => l.Contains(filter, StringComparison.OrdinalIgnoreCase));
        return string.Join('\n', lines.TakeLast(count).Select(l => Text.Truncate(l, 500)));
    }
}

public sealed class TopClientsProbe(Settings settings, LogReader logs, TimeProvider clock) : IProbe
{
    public string Name => "top_clients";
    public bool IsOffered => settings.Diagnostics.Logs.Count > 0;
    public string Description => "Counts the client addresses in a web server access log during the last 24 hours: who sent the most requests, from when to when, with statuses and example paths.";
    public IReadOnlyList<Parameter> Parameters => [new("log", "An access log", settings.Diagnostics.Logs.Select(l => l.Name).ToList())];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) =>
        Count(await logs.ReadAsync(settings.Diagnostics.Logs.First(l => l.Name == arguments["log"]).Path, cancellation), clock.GetUtcNow());

    internal static string Count(IReadOnlyList<string> lines, DateTimeOffset now)
    {
        // Only a line's own client field counts: any other address in it is text the client chose.
        var all = lines.Where(l => !l.StartsWith('#')).Select(l => (Line: l, Ip: l.Split(' ', 2)[0], WebLog.Read(l, TimeZoneInfo.Utc)?.At)).Where(l => IPAddress.TryParse(l.Ip, out _)).ToList();
        if (all.Count == 0) return "No line starts with a client address, so this is not an access log in the common or combined format.";

        // A quiet log goes back for weeks, and who attacked then is long gone. A line without a time may be new.
        var recent = all.Where(l => l.At is null || l.At > now.AddDays(-1)).ToList();
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{lines.Count} lines examined, {recent.Count} requests in the last 24 hours. It is {now.UtcDateTime:u} now.\n"));
        if (recent.Exists(l => l.At is null)) text.AppendLine("Some lines do not say when they were written, so they may be older.");
        var clients = recent.GroupBy(l => l.Ip).OrderByDescending(g => g.Count()).Take(15);
        foreach (var client in clients)
        {
            var examples = client.Select(c => c.Line.Split('"')).Where(p => p.Length > 2).ToList();
            var statuses = examples.Select(p => p[2].Trim().Split(' ')[0]).GroupBy(s => s).OrderByDescending(g => g.Count()).Take(4).Select(g => $"{g.Key}×{g.Count()}");
            var requests = examples.Select(p => Text.Truncate(p[1], 80)).Distinct().Take(3);
            text.AppendLine(CultureInfo.InvariantCulture, $"{client.Key}: {client.Count()} requests{When(client.Select(c => c.At))}; statuses {string.Join(", ", statuses)}; for example {string.Join(" | ", requests)}");
        }

        return text.ToString();
    }

    private static string When(IEnumerable<DateTimeOffset?> times)
    {
        var known = times.OfType<DateTimeOffset>().ToList();
        return known.Count == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $" from {known.Min().UtcDateTime:u} to {known.Max().UtcDateTime:u}");
    }
}

public sealed class DirectorySizeProbe(Settings settings) : IProbe
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public string Name => "directory_sizes";
    public string Description => "The size of a directory, its largest subdirectories and its largest files.";
    public IReadOnlyList<Parameter> Parameters => [new("directory", "The directory", settings.Diagnostics.Directories.Select(d => d.Name).ToList())];

    public Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var root = settings.Diagnostics.Directories.First(d => d.Name == arguments["directory"]).Path;
        return Task.Run(() => Measure(root, cancellation), cancellation);
    }

    private static string Measure(string root, CancellationToken cancellation)
    {
        if (!Directory.Exists(root)) return $"{root} does not exist.";
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var sizes = new Dictionary<string, long>();
        var largest = new PriorityQueue<(string Path, long Size), long>();
        long total = 0;
        var started = Stopwatch.StartNew();
        var complete = true;
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            cancellation.ThrowIfCancellationRequested();
            if (started.Elapsed > Limit)
            {
                complete = false;
                break;
            }

            long size;
            try
            {
                size = file.Length;
            }
            catch (IOException)
            {
                continue;
            }

            total += size;
            var relative = Path.GetRelativePath(root, file.FullName);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length > 1)
            {
                var key = string.Join(Path.DirectorySeparatorChar, parts.Take(Math.Min(2, parts.Length - 1)));
                sizes[key] = sizes.GetValueOrDefault(key) + size;
            }

            largest.Enqueue((relative, size), size);
            if (largest.Count > 15) largest.Dequeue();
        }

        var text = new StringBuilder($"{root}: {Text.Size(total)}{(complete ? "" : " (incomplete: stopped after 20 seconds)")}\nLargest directories:\n");
        foreach (var (name, size) in sizes.OrderByDescending(s => s.Value).Take(15)) text.AppendLine(CultureInfo.InvariantCulture, $"{Text.Size(size)}  {name}");
        text.AppendLine("Largest files:");
        foreach (var (path, size) in largest.UnorderedItems.Select(i => i.Element).OrderByDescending(f => f.Size)) text.AppendLine(CultureInfo.InvariantCulture, $"{Text.Size(size)}  {path}");
        return text.ToString();
    }
}

public sealed class AppSettingProbe(Settings settings) : IProbe
{
    public string Name => "read_setting";
    public string Description => "The current value of one of the application settings that can be changed.";
    public IReadOnlyList<Parameter> Parameters => [new("setting", "The setting", settings.Harness.AppSettings.Select(s => s.Name).ToList())];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var setting = settings.Harness.AppSettings.First(s => s.Name == arguments["setting"]);
        return $"{setting.Name} = {ConfigEditor.Read(setting, await File.ReadAllTextAsync(setting.File, cancellation))}";
    }
}
