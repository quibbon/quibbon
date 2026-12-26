using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Guardkeep.Platform;

namespace Guardkeep.Fleet;

/// <param name="Label">What visitors read. The names of the server and the website stay private.</param>
public sealed record StatusSite(string Server, string Site, string Label);

/// <param name="Id">Part of the address, and as hard to guess as a password.</param>
/// <param name="Note">What the owner wants to tell the visitors, such as planned work.</param>
public sealed record StatusPage(string Id, string Title, string Note, IReadOnlyList<StatusSite> Sites);

/// <summary>How often a website was looked at on one day, and how often it worked.</summary>
public sealed record StatusDay(int Checks, int Up);

/// <summary>
/// Pages for customers, which show whether chosen websites work, today and in the last 30 days. Whoever knows the address of a page sees it without
/// signing in, so there is nothing on it but what the owner wrote and these numbers: no name of a server, no address, no reason of a failure.
/// </summary>
public sealed class StatusPages : BackgroundService
{
    internal const int Days = 30;
    private const int MostPages = 100, MostSites = 50, MostTitle = 80, MostNote = 1000;

    /// <summary>A single failed visit is no outage.</summary>
    private const int MissesUntilDown = 2;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1), SaveEvery = TimeSpan.FromMinutes(15);

    private sealed record Kept(IReadOnlyList<StatusPage> Pages, Dictionary<string, SortedDictionary<string, StatusDay>> Days);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, SortedDictionary<string, StatusDay>> _days;
    private readonly Dictionary<string, (bool? Up, int Misses)> _now = [];
    private readonly string _path;
    private readonly Func<string, string, bool?> _isUp;
    private readonly Func<IEnumerable<(string Server, string Site)>> _choices;
    private readonly TimeProvider _clock;
    private readonly ILogger<StatusPages> _logger;
    private volatile IReadOnlyList<StatusPage> _pages;
    private DateTimeOffset _saved, _looked;

    /// <param name="isUp">Whether a website of a server works now. Null: not known.</param>
    /// <param name="choices">The websites that there are.</param>
    public StatusPages(string path, Func<string, string, bool?> isUp, Func<IEnumerable<(string Server, string Site)>> choices, TimeProvider clock, ILogger<StatusPages> logger)
    {
        (_path, _isUp, _choices, _clock, _logger) = (path, isUp, choices, clock, logger);
        var kept = OwnFile.Read<Kept>(path);
        (_pages, _days) = (kept?.Pages ?? [], kept?.Days ?? []);
    }

    public IReadOnlyList<StatusPage> Pages => _pages;

    public IEnumerable<(string Server, string Site)> Choices => _choices().Distinct();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    Look();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(e, "The status pages could not be saved");
                }
            }
        }
        finally
        {
            lock (_lock)
                if (Pages.Count > 0) Save();
        }
    }

    /// <summary>Counts one look at every website that is on a page.</summary>
    internal void Look()
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            _looked = now;
            var sites = Pages.SelectMany(p => p.Sites).Select(s => (s.Server, s.Site)).Distinct().ToDictionary(Key, s => _isUp(s.Server, s.Site));
            foreach (var gone in _now.Keys.Concat(_days.Keys).Where(k => !sites.ContainsKey(k)).ToList())
            {
                _now.Remove(gone);
                _days.Remove(gone);
            }

            var (today, first) = (DayOf(now), DayOf(now.AddDays(1 - Days)));
            foreach (var (key, up) in sites)
            {
                _now[key] = (up, up == false ? _now.GetValueOrDefault(key).Misses + 1 : 0);
                if (!_days.TryGetValue(key, out var days)) _days[key] = days = [];
                foreach (var old in days.Keys.Where(d => string.CompareOrdinal(d, first) < 0).ToList()) days.Remove(old);
                if (up is null) continue;
                var before = days.GetValueOrDefault(today) ?? new StatusDay(0, 0);
                days[today] = new StatusDay(before.Checks + 1, before.Up + (up.Value ? 1 : 0));
            }

            if (now - _saved >= SaveEvery && Pages.Count > 0) Save();
        }
    }

    /// <param name="id">Of the page to change. Empty: a new one.</param>
    /// <returns>The id of the page.</returns>
    /// <exception cref="RejectedException">Something is missing or not known.</exception>
    public string Put(string id, string? title, string? note, IReadOnlyList<StatusSite?>? sites)
    {
        var (cleanTitle, cleanNote) = (Text.OneLine(title ?? "", MostTitle).Trim(), Text.Clean(note ?? "").Trim());
        if (cleanTitle.Length == 0) throw new RejectedException("Give the page a title.");
        if (cleanNote.Length > MostNote) throw new RejectedException($"The note is longer than {MostNote} characters.");
        var chosen = (sites ?? []).OfType<StatusSite>().Where(s => s is { Server: not null, Site: not null }).DistinctBy(s => (s.Server, s.Site)).Select(s => s with { Label = Text.OneLine(s.Label ?? "", MostTitle).Trim() }).ToList();
        if (chosen.Count is 0 or > MostSites) throw new RejectedException($"Choose 1 to {MostSites} websites.");
        // The name of a website in the settings may say more than a customer should know.
        if (chosen.Exists(s => s.Label.Length == 0)) throw new RejectedException("Give every website the name that visitors will read.");
        lock (_lock)
        {
            var old = Pages.FirstOrDefault(p => p.Id == id);
            if (id.Length > 0 && old is null) throw new RejectedException("This page is not there any more.");
            if (old is null && Pages.Count >= MostPages) throw new RejectedException($"There are {MostPages} pages already.");
            var known = Choices.Concat(old?.Sites.Select(s => (s.Server, s.Site)) ?? []).ToHashSet();
            if (chosen.Find(s => !known.Contains((s.Server, s.Site))) is { } unknown) throw new RejectedException($"There is no website {Text.OneLine(unknown.Site, 100)} on {Text.OneLine(unknown.Server, 50)}.");
            var page = new StatusPage(old?.Id ?? RandomNumberGenerator.GetHexString(32, lowercase: true), cleanTitle, cleanNote, chosen);
            _pages = old is null ? [.. Pages, page] : [.. Pages.Select(p => p.Id == id ? page : p)];
            Save();
            return page.Id;
        }
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (Pages.All(p => p.Id != id)) return false;
            _pages = [.. Pages.Where(p => p.Id != id)];
            Save();
            return true;
        }
    }

    private void Save()
    {
        OwnFile.Write(_path, new Kept(_pages, _days));
        _saved = _clock.GetUtcNow();
    }

    private static string Key((string Server, string Site) site) => $"{site.Server}/{site.Site}";

    private string DayOf(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---- What visitors see ----

    /// <summary>The same routes for the dashboard and for the address of the phones.</summary>
    public static void Map(WebApplication app, StatusPages pages)
    {
        Dashboard.MapFile(app, "/status/page.css", "status.css", "text/css; charset=utf-8");
        app.MapGet("/status/{id}", IResult (string id, HttpContext context) =>
        {
            // It is for those who got the address, not for search engines.
            context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            return pages.Write(id) is { } html ? TypedResults.Content(html, "text/html; charset=utf-8") : TypedResults.NotFound();
        });
    }

    /// <returns>The page as HTML, or null when there is none.</returns>
    internal string? Write(string id)
    {
        lock (_lock)
        {
            if (Pages.FirstOrDefault(p => p.Id == id) is not { } page) return null;
            var states = page.Sites.Select(s => _now.GetValueOrDefault(Key((s.Server, s.Site)))).Select(n => n.Up is null ? (bool?)null : n.Up.Value || n.Misses < MissesUntilDown).ToList();
            var (down, unknown) = (states.Count(s => s == false), states.Count(s => s is null));
            var (kind, all) = down > 0 ? ("bad", down == page.Sites.Count && down > 1 ? "Nothing works at the moment" : page.Sites.Count == 1 ? "It does not work at the moment" : $"{down} of {page.Sites.Count} do not work at the moment")
                : unknown > 0 ? ("none", "The state is not known at the moment") : ("good", "Everything works");

            var html = new StringBuilder();
            html.Append(CultureInfo.InvariantCulture, $"""
                <!doctype html>
                <html lang="en">
                <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta name="robots" content="noindex, nofollow">
                <meta http-equiv="refresh" content="60">
                <title>{Safe(page.Title)}</title>
                <link rel="stylesheet" href="page.css">
                </head>
                <body>
                <main>
                <h1>{Safe(page.Title)}</h1>
                <p class="all {kind}">{all}</p>

                """);
            if (page.Note.Length > 0) html.Append(CultureInfo.InvariantCulture, $"<p class=\"note\">{Safe(page.Note)}</p>\n");
            html.Append("<ul>\n");
            foreach (var (site, state) in page.Sites.Zip(states)) WriteSite(html, site, state);
            var time = TimeZoneInfo.ConvertTime(_looked, _clock.LocalTimeZone);
            html.Append(CultureInfo.InvariantCulture, $"""
                </ul>
                <footer>{(_looked == default ? "The first look comes within a minute." : $"Looked at every minute, last on {time:d MMMM, HH:mm} (UTC{time:zzz}).")} Made with <a href="{Safe(Dashboard.Source)}" rel="noopener noreferrer">{Dashboard.Product}</a>.</footer>
                </main>
                </body>
                </html>
                """);
            return html.ToString();
        }
    }

    private void WriteSite(StringBuilder html, StatusSite site, bool? state)
    {
        var known = _days.GetValueOrDefault(Key((site.Server, site.Site))) ?? [];
        var (checks, up) = (known.Values.Sum(d => d.Checks), known.Values.Sum(d => d.Up));
        var today = TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone);
        html.Append(CultureInfo.InvariantCulture, $"<li><div><b>{Safe(site.Label)}</b> <span class=\"{(state is null ? "none" : state.Value ? "good" : "bad")}\">{(state is null ? "Not known" : state.Value ? "Works" : "Does not work")}</span></div>\n<div class=\"days\" aria-hidden=\"true\">");
        for (var i = Days - 1; i >= 0; i--)
        {
            var date = today.AddDays(-i);
            var day = known.GetValueOrDefault(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var kind = day is null ? "none" : day.Up == day.Checks ? "good" : day.Up >= 0.95 * day.Checks ? "some" : "bad";
            html.Append(CultureInfo.InvariantCulture, $"<i class=\"{kind}\" title=\"{date:d MMMM}: {(day is null ? "not measured" : Percent(day.Checks, day.Up))}\"></i>");
        }

        html.Append(CultureInfo.InvariantCulture, $"</div>\n<p>{(checks == 0 ? "Not measured yet" : $"Worked {Percent(checks, up)} of the time in {(known.Count == 1 ? "the last day" : $"the last {known.Count} days")}")}</p></li>\n");
    }

    /// <summary>It says 100% only when nothing went wrong.</summary>
    internal static string Percent(int checks, int up) => up == checks ? "100%" : string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(10000.0 * up / checks) / 100:0.00}%");

    private static string Safe(string text) => WebUtility.HtmlEncode(text);
}
