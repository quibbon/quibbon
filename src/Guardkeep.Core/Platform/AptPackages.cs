using System.Text.RegularExpressions;

namespace Guardkeep.Platform;

public sealed record PackageUpdate(string Name, string From, string To);

/// <summary>The packages of Debian and Ubuntu.</summary>
public sealed partial class AptPackages(IProcessRunner runner)
{
    public const string Program = "/usr/bin/apt-get";

    // Inst libssl3t64 [3.0.13-0ubuntu3.4] (3.0.13-0ubuntu3.5 Ubuntu:24.04/noble-updates, Ubuntu:24.04/noble-security [amd64])
    [GeneratedRegex(@"^Inst (\S+) \[([^\]]+)\] \((\S+) ([^)]*)\)", RegexOptions.Multiline)]
    private static partial Regex Update();

    public static bool IsUsed => OperatingSystem.IsLinux() && File.Exists(Program);

    /// <summary>What an upgrade would install from the security archive. It only simulates, with the package lists that the system has.</summary>
    /// <exception cref="ProcessFailedException">apt refused.</exception>
    public async Task<IReadOnlyList<PackageUpdate>> SecurityUpdatesAsync(CancellationToken cancellation) => Security(await SimulateAsync(["dist-upgrade"], cancellation));

    /// <summary>What installing these updates would do, in the words of apt.</summary>
    /// <exception cref="ProcessFailedException">apt refused.</exception>
    public async Task<string> SimulateAsync(IReadOnlyList<string> what, CancellationToken cancellation)
    {
        var result = await runner.RunAsync(Program, ["--simulate", "--quiet", .. what], TimeSpan.FromMinutes(2), cancellation);
        return result.ExitCode == 0 ? result.Output : throw new ProcessFailedException($"apt-get: {Text.OneLine(result.Error.Length > 0 ? result.Error : result.Output, 300)}");
    }

    internal static IReadOnlyList<PackageUpdate> Security(string simulation) => Update().Matches(simulation)
        .Where(m => m.Groups[4].Value.Contains("-security", StringComparison.Ordinal) || m.Groups[4].Value.Contains("Debian-Security", StringComparison.Ordinal))
        .Select(m => new PackageUpdate(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)).ToList();

    public static string Describe(IEnumerable<PackageUpdate> packages) => string.Join('\n', packages.Select(p => $"{p.Name} {p.From} → {p.To}"));
}
