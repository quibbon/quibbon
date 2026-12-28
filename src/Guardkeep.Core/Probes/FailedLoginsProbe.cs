using System.Globalization;
using System.Text;
using Guardkeep.Attacks;
using Guardkeep.Platform;

namespace Guardkeep.Probes;

/// <summary>Who tried to log in, from the SSH messages in the journal or the Windows Security event log.</summary>
public sealed class FailedLoginsProbe(IProcessRunner runner) : IProbe
{
    private const int MaxWindowsEvents = 400;

    public string Name => "failed_logins";
    public string Description => "Failed logins of the last 24 hours, counted per address, and on Linux the successful SSH logins.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        try
        {
            var logins = await ReadAsync(runner, cancellation);
            return OperatingSystem.IsWindows() ? CountWindows(logins) : CountSsh(logins);
        }
        catch (ProcessFailedException e)
        {
            return e.Message;
        }
    }

    /// <summary>The logins of the last 24 hours, as far as the log is not too long.</summary>
    /// <exception cref="ProcessFailedException">The log cannot be read.</exception>
    internal static async Task<List<Login>> ReadAsync(IProcessRunner runner, CancellationToken cancellation)
    {
        var timeout = TimeSpan.FromSeconds(30);
        if (!OperatingSystem.IsWindows())
        {
            // The newest come first, so the oldest are lost when there are too many. Every account can write to the journal under the name of sshd,
            // but the system notes who wrote a line, and sshd runs as root.
            var journal = await runner.RunAsync("journalctl", ["--no-pager", "--output=short-unix", "--reverse", "--since=24 hours ago", "--lines=9000", "--identifier=sshd", "--identifier=sshd-session", "_UID=0"], timeout, cancellation);
            return journal.ExitCode == 0 ? SshLog.ReadJournal(journal.Output) : throw new ProcessFailedException($"The journal cannot be read: {journal.Combined}");
        }

        var events = await runner.RunAsync("wevtutil", ["qe", "Security", "/q:*[System[(EventID=4625) and TimeCreated[timediff(@SystemTime) <= 86400000]]]", $"/c:{MaxWindowsEvents}", "/rd:true", "/f:xml"], timeout, cancellation);
        return events.ExitCode == 0 ? SshLog.ReadWindows(events.Output) : throw new ProcessFailedException($"The Security event log cannot be read: {events.Combined}");
    }

    internal static string CountSsh(IReadOnlyList<Login> logins) =>
        $"{Table("Failed SSH logins", logins.Where(l => !l.Succeeded).Select(l => l.Address).ToList())}\n{Table("Successful SSH logins", logins.Where(l => l.Succeeded).Select(l => $"{l.User} from {l.Address} ({l.Method})").ToList())}";

    internal static string CountWindows(IReadOnlyList<Login> logins) =>
        Table("Failed Windows logins", logins.Select(l => l.Address.Length > 0 ? l.Address : "this computer or unknown").ToList()) + (logins.Count >= MaxWindowsEvents ? $"\nOnly the latest {MaxWindowsEvents} were counted." : "");

    private static string Table(string title, List<string> items)
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{title}: {items.Count}\n"));
        foreach (var group in items.GroupBy(i => i).OrderByDescending(g => g.Count()).Take(40)) text.AppendLine(CultureInfo.InvariantCulture, $"{group.Key}: {group.Count()}");
        return text.ToString();
    }
}
