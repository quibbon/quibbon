using System.Globalization;
using System.Text;
using Guardkeep.Platform;
using Guardkeep.Watches;

namespace Guardkeep.Probes;

/// <summary>Why a unit of systemd failed. It works for units that nobody listed, but only while they are failed.</summary>
public sealed class FailedUnitProbe(IProcessRunner runner) : IProbe
{
    public string Name => "failed_unit";
    public string Description => "The state and the latest log messages of a service or job that systemd reports as failed.";
    public IReadOnlyList<Parameter> Parameters => [new("unit", "The failed unit, with its ending, such as backup.service")];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var unit = arguments["unit"];
        await RequireFailedAsync(runner, unit, cancellation);
        var status = await runner.RunAsync("systemctl", ["status", "--no-pager", "--full", "--lines=0", "--", unit], TimeSpan.FromSeconds(10), cancellation);
        var journal = await runner.RunAsync("journalctl", ["--no-pager", "--lines=60", "--output=short-iso", $"--unit={unit}"], TimeSpan.FromSeconds(15), cancellation);
        return $"{status.Combined}\n\nJournal:\n{journal.Combined}";
    }

    /// <exception cref="RejectedException">It is not failed now.</exception>
    public static async Task RequireFailedAsync(IProcessRunner runner, string unit, CancellationToken cancellation)
    {
        var failed = await FailedUnitsWatch.ListAsync(runner, cancellation);
        if (!failed.Contains(unit)) throw new RejectedException($"'{Text.OneLine(unit, 80)}' is not among the failed units: {(failed.Count == 0 ? "there are none" : string.Join(", ", failed))}.");
    }
}

public sealed class ContainerUsageProbe(Settings settings, DockerClient docker) : IProbe
{
    public string Name => "container_usage";
    public string Description => "The CPU, memory, log size and restarts of the monitored containers.";
    public bool IsOffered => settings.Monitor.Services.Exists(ServiceNames.IsContainer);
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var text = new StringBuilder("CPU: 100% is one core\n");
        foreach (var c in (await ContainerWatch.UsageAsync(docker, settings.Monitor.Services.Where(ServiceNames.IsContainer).Select(ServiceNames.Plain), cancellation)).OrderByDescending(c => c.Memory))
            text.AppendLine(CultureInfo.InvariantCulture, $"{c.Name}: CPU {c.CpuPercent:0.#}%, memory {Text.Size(c.Memory)} {(c.MemoryLimit is { } limit ? $"of {Text.Size(limit)}" : "without a limit")}, log {(c.LogBytes is { } log ? Text.Size(log) : "unknown")}, restarts {c.RestartCount}");
        return text.ToString();
    }
}
