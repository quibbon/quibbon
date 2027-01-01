using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Quibbon.Platform;

namespace Quibbon.Attacks;

/// <summary>Who came in over remote desktop. Windows keeps that in a log of its own, which is short and does not roll over within minutes as the Security log may.</summary>
public static partial class RemoteDesktop
{
    private const string Log = "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational";

    /// <exception cref="ProcessFailedException">The log cannot be read.</exception>
    public static async Task<List<Login>> ReadAsync(IProcessRunner runner, TimeSpan back, CancellationToken cancellation)
    {
        // 21: a new session. 25: back in an old one.
        var query = string.Create(CultureInfo.InvariantCulture, $"/q:*[System[(EventID=21 or EventID=25) and TimeCreated[timediff(@SystemTime) <= {(long)back.TotalMilliseconds}]]]");
        var events = await runner.RunAsync("wevtutil", ["qe", Log, query, "/c:400", "/rd:true", "/f:xml"], TimeSpan.FromSeconds(30), cancellation);
        return events.ExitCode == 0 ? Read(events.Output) : throw new ProcessFailedException($"The log of remote desktop cannot be read: {Text.OneLine(events.Combined, 200)}");
    }

    /// <summary>Without those at the screen of the server itself, whose address is the word LOCAL.</summary>
    internal static List<Login> Read(string xml)
    {
        var logins = new List<Login>();
        foreach (var item in xml.Split("</Event>"))
            if (Time().Match(item) is { Success: true } time && Address().Match(item) is { Success: true } address && IPAddress.TryParse(address.Groups[1].Value, out var ip)
                && DateTimeOffset.TryParse(time.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                logins.Add(new Login(at, ip.ToString(), true, WebUtility.HtmlDecode(User().Match(item).Groups[1].Value), "remote desktop"));
        return logins;
    }

    [GeneratedRegex("""<TimeCreated SystemTime=['"]([^'"]+)['"]""")]
    private static partial Regex Time();

    [GeneratedRegex("<Address>([^<]*)</Address>")]
    private static partial Regex Address();

    [GeneratedRegex("<User>([^<]*)</User>")]
    private static partial Regex User();
}
