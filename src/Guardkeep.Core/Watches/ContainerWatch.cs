using System.Globalization;
using System.Text.Json.Nodes;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <param name="MemoryLimit">Null when the container may use all memory of the server.</param>
public sealed record ContainerUsage(string Name, double CpuPercent, long Memory, long? MemoryLimit, long RestartCount, DateTimeOffset? KilledForMemory, long? LogBytes);

/// <summary>What Docker knows about the monitored containers beyond whether they run.</summary>
public sealed class ContainerWatch(Settings settings, DockerClient docker, TimeProvider clock) : IWatch
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly Dictionary<string, List<(DateTimeOffset At, long Count)>> _restarts = [];

    public string Id => "containers";
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var limits = settings.Monitor.Containers;
        var all = await UsageAsync(docker, settings.Monitor.Services.Where(ServiceNames.IsContainer).Select(ServiceNames.Plain), cancellation);
        var now = clock.GetUtcNow();
        var findings = new List<Finding>();
        foreach (var container in all)
        {
            var name = container.Name;
            if (limits.RestartsPerHour > 0 && RestartsInLastHour(name, container.RestartCount, now) is var restarts && restarts >= limits.RestartsPerHour)
                findings.Add(new Finding($"{name}:restarts", $"Container {name} keeps restarting", $"Docker restarted it {restarts} times within an hour."));
            if (now - container.KilledForMemory < Hour)
                findings.Add(new Finding($"{name}:killed", $"Container {name} ran out of memory", $"It was stopped at {container.KilledForMemory:u}, because it needed more memory than it may use{(container.MemoryLimit is { } allowed ? $", {Text.Size(allowed)}" : "")}."));
            if (limits.MemoryPercent > 0 && container.MemoryLimit is { } limit && 100.0 * container.Memory / limit is var used && used > limits.MemoryPercent)
                findings.Add(new Finding($"{name}:memory", $"Container {name} is almost out of memory", string.Create(CultureInfo.InvariantCulture, $"It uses {Text.Size(container.Memory)} of the {Text.Size(limit)} it may use, {used:0}%; the limit is {limits.MemoryPercent:0}%."), 10));
            if (limits.LogMb > 0 && container.LogBytes > limits.LogMb * (1L << 20))
                findings.Add(new Finding($"{name}:log", $"The log of container {name} is very large", $"It has {Text.Size(container.LogBytes.Value)}; the limit is {limits.LogMb} MB. The options max-size and max-file of Docker's log driver keep it small for good."));
        }

        return new WatchReading(findings, []);
    }

    private long RestartsInLastHour(string name, long count, DateTimeOffset now)
    {
        if (!_restarts.TryGetValue(name, out var seen)) _restarts[name] = seen = [];
        // A new container with the same name starts from zero.
        if (seen.Count > 0 && seen[^1].Count > count) seen.Clear();
        seen.Add((now, count));
        seen.RemoveAll(s => now - s.At > Hour);
        return count - seen[0].Count;
    }

    public static async Task<IReadOnlyList<ContainerUsage>> UsageAsync(DockerClient docker, IEnumerable<string> names, CancellationToken cancellation) =>
        (await Task.WhenAll(names.Select(n => UsageAsync(docker, n, cancellation)))).OfType<ContainerUsage>().ToList();

    private static async Task<ContainerUsage?> UsageAsync(DockerClient docker, string name, CancellationToken cancellation)
    {
        if (await docker.InspectAsync(name, cancellation) is not { } container || container["State"]?["Running"]?.GetValue<bool>() != true) return null;
        return Read(name, container, await docker.StatsAsync(name, cancellation), LogSize(container["LogPath"]?.ToString()));
    }

    internal static ContainerUsage Read(string name, JsonNode container, JsonNode? stats, long? log)
    {
        double Number(params string[] path) => path.Aggregate(stats, (node, part) => node?[part])?.GetValue<double>() ?? 0;
        var cpu = Number("cpu_stats", "cpu_usage", "total_usage") - Number("precpu_stats", "cpu_usage", "total_usage");
        var system = Number("cpu_stats", "system_cpu_usage") - Number("precpu_stats", "system_cpu_usage");
        // Files that the kernel can drop at any time are not memory that the container needs.
        var memory = (long)(Number("memory_stats", "usage") - Number("memory_stats", "stats", "inactive_file"));
        var limit = container["HostConfig"]?["Memory"]?.GetValue<long>();
        var killed = container["State"]?["OOMKilled"]?.GetValue<bool>() == true && DateTimeOffset.TryParse(container["State"]?["FinishedAt"]?.ToString(), CultureInfo.InvariantCulture, out var at) ? at : (DateTimeOffset?)null;
        return new ContainerUsage(name, system > 0 ? 100 * cpu / system * Math.Max(1, Number("cpu_stats", "online_cpus")) : 0, Math.Max(0, memory), limit > 0 ? limit : null,
            container["RestartCount"]?.GetValue<long>() ?? 0, killed, log);
    }

    private static long? LogSize(string? path)
    {
        try
        {
            return path is { Length: > 0 } && new FileInfo(path) is { Exists: true } file ? file.Length : null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
