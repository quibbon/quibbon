namespace Guardkeep.Platform;

/// <summary>
/// Runs a program outside of the limits of the helper. Installing packages or making a backup needs what the helper gave up, such as
/// writing to home folders. With systemd it runs as a unit of its own, so it also ends properly when Guardkeep is restarted meanwhile.
/// </summary>
public sealed class FreeRunner(IProcessRunner runner)
{
    /// <param name="user">The account it runs as, or empty for the one of Guardkeep.</param>
    /// <param name="secrets">Environment variables whose values must not show in the list of processes.</param>
    /// <exception cref="ProcessFailedException">It could not be started or did not finish in time.</exception>
    public Task<ProcessResult> RunAsync(string user, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellation, IReadOnlyDictionary<string, string>? secrets = null, params string[] environment)
    {
        if (!OperatingSystem.IsLinux()) return runner.RunAsync(command[0], command.Skip(1).ToList(), timeout, cancellation, environment: secrets);
        var systemd = Directory.Exists("/run/systemd/system");
        // Only their names: systemd-run then takes the values from its own environment.
        var arguments = Arguments(user, command, timeout, systemd ? [.. environment, .. secrets?.Keys ?? []] : environment, systemd);
        // systemd ends it. The rest is for the answer.
        return runner.RunAsync(arguments[0], arguments.Skip(1).ToList(), timeout + TimeSpan.FromSeconds(20), cancellation, environment: secrets);
    }

    internal static IReadOnlyList<string> Arguments(string user, IReadOnlyList<string> command, TimeSpan timeout, IReadOnlyList<string> environment, bool systemd)
    {
        if (!systemd) return [.. user.Length > 0 ? ["runuser", "-u", user, "--"] : Array.Empty<string>(), "env", .. environment, .. command];
        return
        [
            // The user is always named, because only then systemd sets HOME.
            "systemd-run", "--quiet", "--pipe", "--wait", "--collect", $"--uid={(user.Length > 0 ? user : "root")}", $"--property=RuntimeMaxSec={timeout.TotalSeconds:0}", "--property=WorkingDirectory=~",
            .. environment.Select(e => $"--setenv={e}"), "--",
            // systemd fills in variables by itself, and takes two dollar signs for one.
            .. command.Select(c => c.Replace("$", "$$", StringComparison.Ordinal)),
        ];
    }
}
