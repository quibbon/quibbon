using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Quibbon.Platform;

namespace Quibbon.Probes;

/// <summary>Which program listens on which port. It needs the rights of the helper to see the programs of others.</summary>
public sealed partial class PortsProbe(IProcessRunner runner) : IProbe
{
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(10);

    public const string CheckName = "ports";

    public string Name => CheckName;
    public string Description => "The TCP ports this server listens on, with the program behind each, and how many connections are open per state. Shows what holds a port that another program needs.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var network = IPGlobalProperties.GetIPGlobalProperties();
        var states = network.GetActiveTcpConnections().GroupBy(c => c.State).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}: {g.Count()}");
        var listening = await ProgramsAsync(cancellation) is { Count: > 0 } programs ? $"Listening:\n{string.Join('\n', programs)}"
            : $"Listening: {string.Join(", ", network.GetActiveTcpListeners().Select(e => e.ToString()).Distinct().Order(StringComparer.Ordinal))}";
        return $"{listening}\nConnections: {string.Join(", ", states)}";
    }

    /// <returns>Empty when the system does not tell.</returns>
    private async Task<IReadOnlyList<string>> ProgramsAsync(CancellationToken cancellation)
    {
        try
        {
            var result = OperatingSystem.IsWindows() ? await runner.RunAsync("netstat", ["-ano"], Quick, cancellation) : await runner.RunAsync("ss", ["-H", "-l", "-t", "-n", "-p"], Quick, cancellation);
            return result.ExitCode != 0 ? [] : Describe(OperatingSystem.IsWindows() ? ParseNetstat(result.Output) : ParseSs(result.Output), UnitOf);
        }
        catch (ProcessFailedException)
        {
            return [];
        }
    }

    /// <summary>A program that listens for IPv4 and IPv6, or with several processes, is one line.</summary>
    internal static IReadOnlyList<string> Describe(IEnumerable<(string Address, int Port, string Program, int Pid)> all, Func<int, string> unitOf) =>
        all.GroupBy(l => (l.Port, l.Program)).OrderBy(g => g.Key.Port).Select(g =>
        {
            var pid = g.Min(l => l.Pid);
            var unit = pid > 0 ? unitOf(pid) : "";
            return string.Create(CultureInfo.InvariantCulture, $"port {g.Key.Port} on {string.Join(" and ", g.Select(l => l.Address).Distinct().Order(StringComparer.Ordinal))}: {(pid > 0 ? $"{g.Key.Program} (pid {pid}){(unit.Length > 0 ? $" of the {unit}" : "")}" : "program not known")}");
        }).ToList();

    internal static IEnumerable<(string Address, int Port, string Program, int Pid)> ParseSs(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || Split(fields[3]) is not { } place) continue;
            var programs = Program().Matches(line);
            if (programs.Count == 0) yield return (place.Address, place.Port, "", 0);
            foreach (Match program in programs) yield return (place.Address, place.Port, program.Groups["name"].Value, int.Parse(program.Groups["pid"].Value, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>The words in it are translated, but whoever listens has no port on the other side.</summary>
    internal static IEnumerable<(string Address, int Port, string Program, int Pid)> ParseNetstat(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 5 || fields[0] != "TCP" || !fields[2].EndsWith(":0", StringComparison.Ordinal) || Split(fields[1]) is not { } place || !int.TryParse(fields[4], CultureInfo.InvariantCulture, out var pid)) continue;
            yield return (place.Address, place.Port, NameOf(pid), pid);
        }
    }

    private static (string Address, int Port)? Split(string place) =>
        place.LastIndexOf(':') is > 0 and var colon && int.TryParse(place.AsSpan(colon + 1), CultureInfo.InvariantCulture, out var port) ? (place[..colon] is "0.0.0.0" or "[::]" or "*" ? "all addresses" : place[..colon], port) : null;

    private static string NameOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return "a program that has ended";
        }
    }

    /// <summary>The service of systemd that started it, because a name such as python3 says little.</summary>
    private static string UnitOf(int pid)
    {
        try
        {
            return OperatingSystem.IsLinux() && Unit().Match(File.ReadAllText($"/proc/{pid}/cgroup")) is { Success: true } unit ? $"service {unit.Groups[1].Value}" : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    [GeneratedRegex("""\("(?<name>[^"]+)",pid=(?<pid>\d+)""")]
    private static partial Regex Program();

    [GeneratedRegex("""/([^/\n]+)\.service(/|$)""", RegexOptions.Multiline)]
    private static partial Regex Unit();
}
