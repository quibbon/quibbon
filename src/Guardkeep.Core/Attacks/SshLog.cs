using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Guardkeep.Attacks;

/// <param name="User">Only for a successful login. Otherwise it would be whatever a stranger typed.</param>
public sealed record Login(DateTimeOffset At, string Address, bool Succeeded, string User = "", string Method = "");

/// <summary>Reads who tried to log in, from the messages of sshd, and from the Security event log of Windows.</summary>
public static partial class SshLog
{
    /// <summary>One login per attempt, from messages in the order in which they were written.</summary>
    public static List<Login> Read(IEnumerable<(DateTimeOffset At, string Message)> messages)
    {
        var logins = new List<Login>();
        var counted = new HashSet<string>();
        foreach (var (at, message) in messages)
        {
            var line = message.TrimEnd();
            // The address is read from the end of the line, because the user name before it is whatever the stranger typed.
            if (Source().Match(line) is not { Success: true } source || !IPAddress.TryParse(source.Groups["ip"].Value, out var ip)) continue;
            var address = ip.ToString();
            var connection = $"{address} {source.Groups["port"].Value}";
            if (WrongPassword().IsMatch(line))
            {
                logins.Add(new Login(at, address, false));
                counted.Add(connection);
            }
            else if (GaveUp().IsMatch(line))
            {
                // After a wrong password, sshd also reports the end of the same connection. Only a connection without one, such as with a wrong key, counts here.
                if (!counted.Remove(connection)) logins.Add(new Login(at, address, false));
            }
            else if (Success().Match(line) is { Success: true } login) logins.Add(new Login(at, address, true, login.Groups["user"].Value, login.Groups["method"].Value));
        }

        return logins;
    }

    /// <summary>The output of <c>journalctl --output=short-unix --reverse</c>.</summary>
    public static List<Login> ReadJournal(string output) => Read(output.Split('\n').Reverse()
        .Select(l => JournalLine().Match(l)).Where(m => m.Success)
        .Select(m => (DateTimeOffset.FromUnixTimeSeconds(long.Parse(m.Groups["at"].Value, CultureInfo.InvariantCulture)), m.Groups["message"].Value)));

    /// <summary>The failed logins (event 4625) from <c>wevtutil /f:xml</c>. The address is empty for this computer.</summary>
    public static List<Login> ReadWindows(string xml)
    {
        var logins = new List<Login>();
        foreach (var item in xml.Split("</Event>"))
            if (WindowsTime().Match(item) is { Success: true } time && WindowsAddress().Match(item) is { Success: true } address
                && DateTimeOffset.TryParse(time.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                logins.Add(new Login(at, IPAddress.TryParse(address.Groups[1].Value, out var ip) ? ip.ToString() : "", false));
        return logins;
    }

    [GeneratedRegex(@"^(?<at>\d{9,11})\.\d+ \S+ \S+?: (?<message>.*)$")]
    private static partial Regex JournalLine();

    [GeneratedRegex(@"\s(?<ip>[0-9a-fA-F.:]+) port (?<port>\d+)( ssh2)?(: .*)?( \[preauth\])?$")]
    private static partial Regex Source();

    [GeneratedRegex("^Failed ")]
    private static partial Regex WrongPassword();

    [GeneratedRegex("^(Connection (closed|reset) by|Disconnected from) (invalid|authenticating) user ")]
    private static partial Regex GaveUp();

    [GeneratedRegex(@"^Accepted (?<method>\S+) for (?<user>\S+) from ")]
    private static partial Regex Success();

    [GeneratedRegex("""<TimeCreated SystemTime=['"]([^'"]+)['"]""")]
    private static partial Regex WindowsTime();

    [GeneratedRegex("""<Data Name=['"]IpAddress['"]>([^<]*)</Data>""")]
    private static partial Regex WindowsAddress();
}
