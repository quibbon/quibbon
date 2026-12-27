using System.Net;
using Guardkeep.Platform;

namespace Guardkeep.Attacks;

/// <summary>
/// Whether clear attackers are blocked for a day without asking a person. Off until somebody switches it on for this server. It goes through
/// the harness like every action, so protected addresses stay reachable and a dry run changes nothing.
/// </summary>
/// <param name="path">Null: nothing is kept.</param>
public sealed class AutoBlock(string? path, TimeProvider clock)
{
    /// <summary>Who approved it, in the audit log and on the dashboard.</summary>
    public const string By = "automatic blocking";

    /// <summary>More than so many in an hour rather means that a rule is wrong. The others wait for a person.</summary>
    private const int MostPerHour = 60;

    private sealed record Kept(bool IsOn);

    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _done = [];
    private bool _isOn = path is not null && OwnFile.Read<Kept>(path) is { IsOn: true };

    public bool IsOn
    {
        get
        {
            lock (_lock) return _isOn;
        }
    }

    public void Switch(bool on)
    {
        lock (_lock)
        {
            if (path is not null) OwnFile.Write(path, new Kept(on));
            _isOn = on;
        }
    }

    internal bool TryTake()
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            while (_done.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromHours(1)) _done.Dequeue();
            if (!_isOn || _done.Count >= MostPerHour) return false;
            _done.Enqueue(now);
            return true;
        }
    }
}

/// <summary>Cloudflare passes on the visitors of many websites. When a web server does not know their own addresses, its log has those of Cloudflare, and blocking one locks everybody behind it out.</summary>
public static class SharedAddresses
{
    // From https://www.cloudflare.com/ips-v4 and ips-v6.
    private static readonly IPNetwork[] Cloudflare =
    [
        .. new[]
        {
            "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18", "108.162.192.0/18", "190.93.240.0/20", "188.114.96.0/20",
            "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13", "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
            "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32", "2a06:98c0::/29", "2c0f:f248::/32",
        }.Select(IPNetwork.Parse),
    ];

    public static bool Contains(IPAddress address) => Cloudflare.Any(n => n.Contains(address));
}
