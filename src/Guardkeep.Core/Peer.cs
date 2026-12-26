using System.Globalization;
using System.Text.RegularExpressions;

namespace Guardkeep;

/// <summary>
/// Another Guardkeep, as one line that people copy: <c>address:port/id</c>, or only the id of one that calls by itself.
/// The id is the fingerprint of its public key. Nothing in the line is secret.
/// </summary>
public sealed partial record Peer(string Host, int Port, string Id)
{
    public const int DefaultPort = 5089;

    /// <summary>Whether this side knows where to call, instead of waiting for a call.</summary>
    public bool HasAddress => Host.Length > 0;

    public string Address => $"{(Host.Contains(':') ? $"[{Host}]" : Host)}:{Port.ToString(CultureInfo.InvariantCulture)}";

    public override string ToString() => HasAddress ? $"{Address}/{Id}" : Id;

    public static Peer? Parse(string text)
    {
        var match = Line().Match(text.Trim());
        if (!match.Success) return null;
        var port = match.Groups["port"].Success ? int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture) : DefaultPort;
        return port is < 1 or > 65535 ? null : new Peer(match.Groups["host"].Value.Trim('[', ']'), port, match.Groups["id"].Value.ToLowerInvariant());
    }

    [GeneratedRegex(@"\A(?:(?<host>\[[0-9a-fA-F:.]+\]|[A-Za-z0-9](?:[A-Za-z0-9.-]{0,252}))(?::(?<port>[0-9]{1,5}))?/)?(?<id>[0-9a-fA-F]{64})\z")]
    private static partial Regex Line();
}
