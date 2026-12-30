using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Quibbon.Attacks;

/// <param name="Method">Null: the request could not be read, such as binary data.</param>
/// <param name="Refused">nginx refused it, because this client sends too many.</param>
public sealed record Request(DateTimeOffset At, string Address, string? Method, string Path, int Status, string Agent = "", bool Refused = false)
{
    /// <summary>How many bytes the answer had, or 0 when the log does not say it.</summary>
    public long Size { get; init; }
}

/// <summary>Reads the access logs of nginx and Apache in the common and combined format, and the rate limit messages in the error log of nginx.</summary>
public static partial class WebLog
{
    /// <param name="zone">The time zone of the error log, which does not say it. The access log does.</param>
    public static Request? Read(string line, TimeZoneInfo zone)
    {
        if (Access().Match(line) is { Success: true } access)
        {
            if (Address(access) is not { } client || !DateTimeOffset.TryParseExact(access.Groups["time"].Value, "dd/MMM/yyyy:HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
            var parts = access.Groups["request"].Value.Split(' ');
            var isReadable = parts.Length >= 2 && parts[0].Length > 0 && parts[0].All(char.IsAsciiLetterOrDigit);
            return new Request(at, client, isReadable ? parts[0] : null, isReadable ? parts[1] : "", int.Parse(access.Groups["status"].Value, CultureInfo.InvariantCulture), access.Groups["agent"].Value) { Size = long.TryParse(access.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 0 };
        }

        if (Limited().Match(line) is not { Success: true } limited || Address(limited) is not { } refused
            || !DateTime.TryParseExact(limited.Groups["time"].Value, "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        return new Request(new DateTimeOffset(local, zone.GetUtcOffset(local)), refused, "", "", 0, Refused: true);
    }

    private static string? Address(Match match)
    {
        if (!IPAddress.TryParse(match.Groups["ip"].Value, out var address)) return null;
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    // The user name after the address is chosen by the client and may contain spaces.
    [GeneratedRegex("""^(?<ip>[0-9a-fA-F.:]+) \S+ .*?\[(?<time>\d\d/[A-Za-z]{3}/\d{4}:\d\d:\d\d:\d\d [+-]\d{4})\] "(?<request>(?:[^"\\]|\\.)*)" (?<status>\d{3}) (?<size>\d+|-)(?: "(?:[^"\\]|\\.)*" "(?<agent>(?:[^"\\]|\\.)*)")?""")]
    private static partial Regex Access();

    [GeneratedRegex(@"^(?<time>\d{4}/\d\d/\d\d \d\d:\d\d:\d\d) \[\w+\] \d+#\d+: (?:\*\d+ )?limiting (?:requests|connections)[^\r\n]*?, client: (?<ip>[0-9a-fA-F.:]+)")]
    private static partial Regex Limited();
}
