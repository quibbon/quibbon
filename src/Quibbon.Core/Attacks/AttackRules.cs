using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Quibbon.Attacks;

/// <param name="Source">An address, or a network such as 203.0.113.0/24.</param>
/// <param name="What">What it does, in a few words. It contains nothing that a stranger wrote.</param>
/// <param name="GotIn">Somebody also logged in from there.</param>
public sealed record Attack(string Source, string What, string Details, bool GotIn = false)
{
    public const string KeyPrefix = "attack:";
    private const string LoginKey = "login:", AnsweredKey = "answered:";

    /// <summary>A login after guessing is news, even when people know of the guessing. So is an answer to a scanner.</summary>
    public string Key => GotIn ? $"{KeyPrefix}{LoginKey}{Source}" : IsAnswered ? $"{KeyPrefix}{AnsweredKey}{Source}" : KeyPrefix + Source;

    public string Title => GotIn ? $"Login from {Source} after many failed ones" : IsAnswered ? $"The website answered {Source}, who looks for secret files" : $"Possible attack from {Source}: {What}";

    /// <summary>The website may have given it a file that nobody should get, such as <c>.env</c>.</summary>
    public bool IsAnswered { get; init; }

    /// <summary>Not null: it surely got nothing, so the rules can explain it without the LLM.</summary>
    public KnownAttack? Known { get; init; }

    public static bool IsAnsweredKey(string key) => key.StartsWith(KeyPrefix + AnsweredKey, StringComparison.Ordinal);

    /// <summary>The address behind the problem with this key, or null when it is none, or a whole network.</summary>
    public static string? AddressOf(string? key)
    {
        if (key?.StartsWith(KeyPrefix, StringComparison.Ordinal) != true) return null;
        var source = key[(key.StartsWith(KeyPrefix + LoginKey, StringComparison.Ordinal) ? KeyPrefix.Length + LoginKey.Length : IsAnsweredKey(key) ? KeyPrefix.Length + AnsweredKey.Length : KeyPrefix.Length)..];
        return IPAddress.TryParse(source, out _) ? source : null;
    }

    /// <summary>The range around the attacker with this key, or null when it is none: 256 addresses, and for IPv6 what one customer usually has.</summary>
    public static string? RangeOf(string? key) => key?.StartsWith(KeyPrefix, StringComparison.Ordinal) != true ? null : AddressOf(key) is { } address ? AttackRules.NetworkOf(address) : key[KeyPrefix.Length..];

    /// <summary>The last login or request from there.</summary>
    public DateTimeOffset? LastAt { get; init; }

    /// <summary>So clearly hostile that <see cref="AutoBlock"/> may block it without a person.</summary>
    public bool IsClear { get; init; }

    /// <summary>A single address that got nowhere may be blocked without a person, if the operator allows that.</summary>
    public bool MayActAlone => !GotIn && !IsAnswered && !Source.Contains('/', StringComparison.Ordinal);
}

/// <summary>
/// The detectors of Homunculus.Sec. They look at what the logs hold now and keep no state, so a restart changes nothing. Guessing
/// counts for a day, because the same attackers come back every hour, and web requests count for an hour. When an attacker is quiet for that long or is blocked, the attack is over.
/// </summary>
public static partial class AttackRules
{
    private static readonly TimeSpan Recent = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private const int DeniedPerMinute = 30;
    private const int RefusedPerMinute = 10;
    private const int ScannerScore = 10;

    /// <summary>So many different pages that do not exist are a scan, even without anything else suspicious.</summary>
    private const int ManyMissing = 30;

    /// <summary>For a block without a person: nobody mistypes a password so often in a day, or asks for so many different things that only an attacker looks for and gets none.</summary>
    private const int ClearLogins = 20, ClearProbes = 5;

    /// <summary>Enough of what no visitor ever asks for. One alone does not count, because another website can make the browser of a visitor send it.</summary>
    private const int CertainProbes = 2;

    /// <summary>So many different programs that got pages from one address are rather several people, such as an office or those behind a proxy.</summary>
    private const int SharedAgents = 3;

    /// <summary>Fewer failed logins than this are not worth a block.</summary>
    private const int LoginsWorthBlocking = 10;

    private const int NetworkAddresses = 3;
    private const int NetworkLoginsPerAddress = 3;

    /// <param name="ignore">Addresses that cannot be blocked, and those that already are.</param>
    /// <returns>The worst first.</returns>
    public static List<Attack> Find(IEnumerable<Login> logins, IEnumerable<Request> requests, AttackSettings settings, Func<IPAddress, bool> ignore, DateTimeOffset now)
    {
        var limit = now + Minute; // A time in the future is not from this log.
        var byLogin = logins.Where(l => l.Address.Length > 0 && l.At > now - Day && l.At < limit).GroupBy(l => l.Address).Where(g => !ignore(IPAddress.Parse(g.Key))).ToDictionary(g => g.Key, g => g.OrderBy(l => l.At).ToList());
        var byRequest = requests.Where(r => r.At > now - Recent && r.At < limit).GroupBy(r => r.Address).Where(g => !ignore(IPAddress.Parse(g.Key))).ToDictionary(g => g.Key, g => g.OrderBy(r => r.At).ToList());

        var pages = new Lazy<HashSet<long>>(() => StandardPages(byRequest.Values.SelectMany(r => r)));
        var found = new List<(Attack Attack, int Size)>();
        foreach (var address in byLogin.Keys.Union(byRequest.Keys))
        {
            var signs = new List<(string What, string Details)>();
            var own = byLogin.GetValueOrDefault(address) ?? [];
            var sent = byRequest.GetValueOrDefault(address) ?? [];
            var failed = own.Where(l => !l.Succeeded).ToList();
            Guessing(failed, settings, signs);
            var guessed = signs.Count > 0;
            Web(sent, settings, signs);
            if (signs.Count == 0) continue;

            var details = string.Join('\n', signs.Select(s => s.Details));
            var isShared = SharedAddresses.Contains(IPAddress.Parse(address));
            if (isShared) details += "\nThis address belongs to Cloudflare, which passes on the visitors of many websites. Blocking it would lock out all who come through it.";
            var isClear = !isShared && !own.Exists(l => l.Succeeded) && (failed.Count >= ClearLogins || IsHostile(sent));
            var entered = guessed ? own.Where(l => l.Succeeded && l.At > failed[0].At).ToList() : [];
            if (entered.Count > 0)
                details += $"\nSomebody logged in from this address: {string.Join(", ", entered.TakeLast(3).Select(l => $"{l.User} with {l.Method} at {l.At.UtcDateTime:u}"))}. If that was nobody you know, the server is taken over.";
            var what = string.Join(", ", signs.Select(s => s.What));
            var answered = sent.Where(r => r.Status is >= 200 and < 300 && IsSuspicious(r) && !pages.Value.Contains(r.Size)).ToList();
            var secrets = answered.Where(r => Secret().IsMatch(PathOf(r))).Select(r => Text.OneLine(PathOf(r), 60)).Distinct().ToList();
            if (secrets.Count > 0) details += $"\nThe website did not refuse {string.Join(" ", secrets.Take(3))}. Look at once whether that is a file which nobody should get.";
            // Whether a login page let somebody in is not in the log.
            var isKnown = answered.Count == 0 && !own.Exists(l => l.Succeeded) && !signs.Exists(s => s.What == Denied);
            found.Add((new Attack(address, what, details, entered.Count > 0)
            {
                IsClear = isClear, IsAnswered = entered.Count == 0 && secrets.Count > 0, Known = isKnown ? new KnownAttack(address, what, [], !isShared && (sent.Count > 0 && signs.Count > (guessed ? 1 : 0) || failed.Count >= LoginsWorthBlocking)) : null, LastAt = own.Select(l => l.At).Concat(sent.Select(r => r.At)).Max(),
            }, failed.Count + sent.Count));
        }

        // Blocking a range must not lock out somebody who signs in from it.
        var trusted = byLogin.Where(b => b.Value.Exists(l => l.Succeeded)).Select(b => NetworkOf(b.Key)).ToHashSet();

        // Several addresses of one network, each too quiet to be noticed alone.
        var reported = found.Select(f => f.Attack.Source).ToHashSet();
        foreach (var network in byLogin.Where(b => !reported.Contains(b.Key) && b.Value.All(l => !l.Succeeded) && b.Value.Count >= NetworkLoginsPerAddress).GroupBy(b => NetworkOf(b.Key)).ToList())
        {
            var total = network.Sum(b => b.Value.Count);
            if (network.Count() < NetworkAddresses || total < settings.LoginsPerDay) continue;
            var busiest = network.OrderByDescending(b => b.Value.Count).Take(5).Select(b => $"{b.Key} ({b.Value.Count})");
            const string together = "password guessing from several addresses";
            found.Add((new Attack(network.Key, together, $"{network.Count()} addresses of this network made {total} failed logins in 24 hours. The busiest: {string.Join(", ", busiest)}.") { LastAt = network.SelectMany(b => b.Value).Max(l => l.At), Known = trusted.Contains(network.Key) ? null : new KnownAttack(network.Key, together, [], IsWorthBlocking: true) }, total));
        }

        // Then it makes more sense to block the range than one after the other.
        foreach (var range in found.Where(f => !f.Attack.Source.Contains('/', StringComparison.Ordinal)).GroupBy(f => NetworkOf(f.Attack.Source)).Where(g => g.Count() > 1).ToList())
            foreach (var one in range)
            {
                var others = range.Where(o => o != one).Take(10).Select(o => o.Attack.Source).ToList();
                found[found.IndexOf(one)] = (one.Attack with { Details = $"{one.Attack.Details}\nOther addresses of the range {range.Key} attack too: {string.Join(", ", others)}.", Known = one.Attack.Known is { } known && !trusted.Contains(range.Key) ? known with { Neighbours = others } : one.Attack.Known }, one.Size);
            }

        return found.OrderByDescending(f => f.Attack.GotIn).ThenByDescending(f => f.Attack.IsAnswered).ThenByDescending(f => f.Size).Select(f => f.Attack).ToList();
    }

    private static void Guessing(List<Login> failed, AttackSettings settings, List<(string, string)> signs)
    {
        var burst = Most(failed.Select(l => l.At), Minute);
        if (burst >= settings.LoginsPerMinute || failed.Count >= settings.LoginsPerDay)
            signs.Add(("password guessing", Say($"{failed.Count} failed logins to the server in 24 hours, at most {burst} within a minute.")));
    }

    private static void Web(List<Request> all, AttackSettings settings, List<(string, string)> signs)
    {
        var refused = Most(all.Where(r => r.Refused).Select(r => r.At), Minute);
        var requests = all.Where(r => !r.Refused).ToList();
        var flood = Most(requests.Select(r => r.At), TimeSpan.FromSeconds(10));
        if (flood >= settings.RequestsPerTenSeconds) signs.Add(("flooding the website", Say($"{flood} web requests within 10 seconds.")));
        else if (refused >= RefusedPerMinute) signs.Add(("flooding the website", Say($"nginx refused {refused} of its requests within a minute, because it sends too many.")));

        var denied = Most(requests.Where(r => r.Status is 401 or 403).Select(r => r.At), Minute);
        if (denied >= DeniedPerMinute) signs.Add((Denied, Say($"{denied} web requests within a minute were denied with status 401 or 403.")));

        if (Scan(requests) is { } scan) signs.Add(("scanning the website for weak spots", scan));
    }

    private const string Denied = "trying to get into the website";

    /// <summary>Also with escaped letters, so nobody hides an address by writing it differently.</summary>
    private static bool IsSuspicious(Request request)
    {
        var plain = Uri.UnescapeDataString(request.Path);
        return Probe().IsMatch(request.Path) || Injection().IsMatch(request.Path) || Probe().IsMatch(plain) || Injection().IsMatch(plain) || request.Method is null || !Methods.Contains(request.Method);
    }

    private static string PathOf(Request request) => Uri.UnescapeDataString(request.Path.Split('?')[0]);

    /// <summary>
    /// Many websites answer every address with the same page and status 200. The sizes of answers that at least two harmless addresses got too
    /// are such pages, so they tell a scanner nothing.
    /// </summary>
    private static HashSet<long> StandardPages(IEnumerable<Request> requests) =>
        requests.Where(r => r.Size > 0 && r.Status is >= 200 and < 300).GroupBy(r => r.Size)
            .Where(g => g.Where(r => !IsSuspicious(r)).Select(r => PathOf(r).ToLowerInvariant()).Distinct().Take(2).Count() == 2).Select(g => g.Key).ToHashSet();

    /// <summary>Somebody who gets one of these pages may be the owner of the website at work.</summary>
    private static bool IsHostile(List<Request> requests)
    {
        var asked = requests.Where(r => Probe().IsMatch(r.Path) || Injection().IsMatch(r.Path)).ToList();
        if (!asked.TrueForAll(r => r.Refused || r.Status is >= 300)) return false;
        return Different(asked) >= ClearProbes
            || Different(asked.Where(IsCertain)) >= CertainProbes && requests.Where(r => r.Status is >= 200 and < 300).Select(r => r.Agent).Distinct().Count() < SharedAgents;
    }

    private static bool IsCertain(Request request) => Certain().IsMatch(request.Path) || Injection().IsMatch(request.Path);

    private static int Different(IEnumerable<Request> requests) => requests.Select(r => r.Path.Split('?')[0].ToLowerInvariant()).Distinct().Count();

    /// <summary>Every different suspicious thing counts once, so a visitor with one broken link stays harmless however often it is followed.</summary>
    private static string? Scan(List<Request> requests)
    {
        var missing = new HashSet<string>();
        var (probes, injections, methods) = (new HashSet<string>(), new HashSet<string>(), new HashSet<string>());
        foreach (var request in requests)
        {
            if (request.Method is null) methods.Add("unreadable data");
            else if (!Methods.Contains(request.Method)) methods.Add(Text.OneLine(request.Method, 12));
            var path = Text.OneLine(request.Path.Split('?')[0].ToLowerInvariant(), 60);
            if (request.Status >= 400 && path.Length > 0 && !Harmless.Contains(path)) missing.Add(path);
            if (Probe().IsMatch(request.Path)) probes.Add(path);
            if (Injection().IsMatch(request.Path)) injections.Add(path);
        }

        var score = missing.Count + 4 * probes.Count + 5 * injections.Count + 3 * methods.Count
            + (requests.Exists(r => r.Status == 400) ? 2 : 0) + (requests.Exists(r => Tool().IsMatch(r.Agent)) ? 1 : 0);
        if (Different(requests.Where(IsCertain)) < CertainProbes && (score < ScannerScore || (probes.Count + injections.Count + methods.Count == 0 && missing.Count < ManyMissing))) return null;

        var kinds = new[] { ("addresses that only scanners ask for", probes), ("attempts to break out of the website or to inject code", injections), ("unusual requests", methods), ("different pages that failed", missing) }
            .Where(k => k.Item2.Count > 0).Select(k => Say($"{k.Item2.Count} {k.Item1}, such as {string.Join(" ", k.Item2.Take(3))}"));
        var statuses = requests.GroupBy(r => r.Status / 100).OrderBy(g => g.Key).Select(g => Say($"{g.Key}xx: {g.Count()}"));
        return Say($"{requests.Count} web requests in the last hour: {string.Join("; ", kinds)}. Answers: {string.Join(", ", statuses)}.");
    }

    /// <summary>The most events within any span of this length.</summary>
    internal static int Most(IEnumerable<DateTimeOffset> times, TimeSpan span)
    {
        var (window, most) = (new Queue<DateTimeOffset>(), 0);
        foreach (var time in times.Order())
        {
            window.Enqueue(time);
            while (time - window.Peek() >= span) window.Dequeue();
            most = Math.Max(most, window.Count);
        }

        return most;
    }

    internal static string NetworkOf(string address)
    {
        var ip = IPAddress.Parse(address);
        var length = ip.AddressFamily == AddressFamily.InterNetwork ? 24 : 64;
        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, length / 8, bytes.Length - length / 8);
        return Say($"{new IPAddress(bytes)}/{length}");
    }

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "GET", "POST", "HEAD", "OPTIONS", "PUT", "DELETE", "PATCH" };

    /// <summary>Browsers and search engines ask for these, whether a website has them or not.</summary>
    private static readonly HashSet<string> Harmless = new(StringComparer.Ordinal)
    {
        "/", "/favicon.ico", "/robots.txt", "/sitemap.xml", "/ads.txt", "/humans.txt", "/apple-touch-icon.png", "/apple-touch-icon-precomposed.png",
    };

    [GeneratedRegex(@"(?:^|/)(?:\.env|\.git/|\.aws/|\.ssh/|wp-login\.php|xmlrpc\.php|wp-admin|phpmyadmin|pma/|\.DS_Store|cgi-bin/|boaform|actuator/|vendor/phpunit|etc/passwd|\.\./)", RegexOptions.IgnoreCase)]
    private static partial Regex Probe();

    /// <summary>What no website has for its visitors. The other probes are for pages that a website may really have, such as the login of WordPress.</summary>
    [GeneratedRegex(@"(?:^|/)(?:\.env|\.git/|\.aws/|\.ssh/|\.DS_Store|cgi-bin/|boaform|vendor/phpunit)|etc/passwd|\.\./", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();

    /// <summary>Only attackers ask for these. A website may have scripts in cgi-bin, so that is not among them.</summary>
    [GeneratedRegex(@"(?:^|/)(?:\.env|\.git/|\.aws/|\.ssh/|boaform|vendor/phpunit)|etc/passwd|\.\./", RegexOptions.IgnoreCase)]
    private static partial Regex Certain();

    [GeneratedRegex(@"\.\./|%2e%2e|%00|union(\s|%20|\+)select|<script|\$\{jndi|/bin/(ba)?sh|eval\(|base64_decode|;wget|;curl", RegexOptions.IgnoreCase)]
    private static partial Regex Injection();

    [GeneratedRegex("sqlmap|nikto|nmap|masscan|zgrab|gobuster|dirbuster|wpscan|nuclei|fuzz|python-requests|go-http-client|libwww", RegexOptions.IgnoreCase)]
    private static partial Regex Tool();
}
