using System.Text.Json;
using System.Text.Json.Nodes;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>What the disks say about themselves, through smartctl. Many disks warn before they fail.</summary>
public sealed class DiskHealthWatch(IProcessRunner runner) : IWatch
{
    public static readonly string? Program = new[] { "/usr/sbin/smartctl", "/usr/bin/smartctl" }.FirstOrDefault(File.Exists);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public string Id => "disk-health";
    public TimeSpan Every => TimeSpan.FromHours(6);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var (findings, lines) = (new List<Finding>(), new List<string>());
        foreach (var device in Read((await runner.RunAsync(Program!, ["--scan", "--json=c"], Timeout, cancellation)).Output)?["devices"]?.AsArray() ?? [])
        {
            if (device?["name"]?.ToString() is not { } name) continue;
            // The exit code has a bit for every kind of warning, so the answer counts and not the code.
            var answer = Read((await runner.RunAsync(Program!, ["--json=c", "--info", "--health", "--attributes", "--device", device["type"]?.ToString() ?? "auto", name], Timeout, cancellation)).Output);
            // The virtual disks of a rented server know nothing about themselves.
            if (answer?["smart_status"]?["passed"] is null) continue;
            var warnings = Warnings(answer);
            var model = answer["model_name"]?.ToString() ?? "disk";
            lines.Add($"Disk health {name} ({model}): {(warnings.Count == 0 ? "good" : string.Join(", ", warnings))}");
            if (warnings.Count > 0) findings.Add(new Finding(name, $"Disk {name} may be about to fail", $"{model}: {string.Join(", ", warnings)}. Check that there is a fresh backup, and plan to replace it."));
        }

        return new WatchReading(findings, lines);
    }

    internal static IReadOnlyList<string> Warnings(JsonNode answer)
    {
        var warnings = new List<string>();
        if (answer["smart_status"]?["passed"]?.GetValue<bool>() == false) warnings.Add("the disk itself reports that it is failing");
        foreach (var attribute in answer["ata_smart_attributes"]?["table"]?.AsArray() ?? [])
        {
            var what = attribute?["id"]?.GetValue<int>() switch { 197 => "sectors that cannot be read", 198 => "sectors that cannot be corrected", _ => null };
            if (what is not null && attribute!["raw"]?["value"]?.GetValue<long>() is > 0 and var count) warnings.Add($"{count} {what}");
        }

        var nvme = answer["nvme_smart_health_information_log"];
        if (nvme?["critical_warning"]?.GetValue<int>() is > 0 and var warning) warnings.Add($"critical warning {warning}");
        if (nvme?["percentage_used"]?.GetValue<int>() is >= 90 and var used) warnings.Add($"{used}% of its expected life is used");
        if (nvme?["media_errors"]?.GetValue<long>() is > 0 and var errors) warnings.Add($"{errors} media errors");
        return warnings;
    }

    private static JsonNode? Read(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw new ProcessFailedException($"smartctl answered: {Text.OneLine(json, 200)}");
        }
    }
}
