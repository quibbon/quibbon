using Quibbon.Incidents;
using Quibbon.Metrics;
using Quibbon.Rules;

namespace Quibbon.Fleet;

/// <summary>A website of a server.</summary>
/// <param name="IsUp">Whether it works on the server itself. Null: not known yet.</param>
public sealed record Site(string Name, string Url, double DownMinutes, bool? IsUp)
{
    /// <summary>The server says that the name of the website leads to another machine.</summary>
    public bool? IsElsewhere { get; init; }
}

/// <summary>How the hub sees a website of a server.</summary>
/// <param name="IsUp">Null: it cannot be checked from here, and the note says why.</param>
public sealed record OutsideStatus(string Name, bool? IsUp, int LatencyMs, string Note);

/// <summary>
/// Visits the websites of all servers from the network of the hub, as a visitor would. That finds what a server cannot see itself: a closed
/// firewall, a wrong DNS entry, an expired certificate. A site that is down opens an incident of the hub, whose LLM can look at that server.
/// </summary>
/// <param name="isOnline">Whether the hub itself has internet access.</param>
public sealed class OutsideWatch(Hub hub, IncidentStore store, IncidentDesk desk, HttpClient http, Func<CancellationToken, Task<bool>> isOnline, TimeProvider clock, ILogger<OutsideWatch> logger) : BackgroundService
{
    private const int MaxSites = 20;

    /// <summary>One failed visit is no outage, so it takes at least three in a row.</summary>
    private const double LeastDownMinutes = 2;
    private const string KeyPrefix = "website-down:";

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private readonly WebsiteChecker _checker = new(http);

    /// <summary>Only its rules for websites are used. It gets the sites of each round.</summary>
    private readonly MonitorSettings _sites = new();
    private RuleEngine? _rules;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await VisitAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Checking the websites from outside failed");
            }
        }
    }

    internal async Task VisitAsync(CancellationToken cancellation)
    {
        if (_rules is null)
        {
            _rules = new RuleEngine(_sites);
            _rules.Restore(store.All.Where(i => i.HoldsRule).Select(i => i.RuleKey!));
        }

        // The hub's own server cannot be seen from outside here.
        var visits = await Task.WhenAll(hub.Members.Where(m => m.Name != Hub.Local && m.Summary is { Websites: not null })
            .SelectMany(m => m.Summary!.Websites.Where(s => s is { Name: not null, Url: not null }).DistinctBy(s => s.Name).Take(MaxSites).Select(s => VisitAsync(m, s, cancellation))));

        if (visits.Any(v => v.Status is { Up: false }) && !await isOnline(cancellation))
        {
            // Nothing can be said about any website now, so nothing opens and nothing closes.
            foreach (var member in visits.GroupBy(v => v.Member)) member.Key.Outside = [.. member.Select(v => new OutsideStatus(v.Site.Name, null, 0, "The hub has no internet access."))];
            return;
        }

        foreach (var member in visits.GroupBy(v => v.Member))
            member.Key.Outside = [.. member.Select(v => new OutsideStatus(Text.OneLine(v.Site.Name, 100), v.Status?.Up, v.Status?.LatencyMs ?? 0, v.Status is { } status ? Reason(status) : v.Note))];

        // What customers look after is for them to see, and opens nothing for the team.
        var judged = visits.Where(v => !hub.IsTheirs(v.Member.Name) && v.Status is { } status && (status.Up || _rules.IsOpen(Key(v)) || !IsKnown(v))).ToList();
        _sites.Websites = judged.Select(v => new WebsiteSettings { Name = Name(v), DownMinutes = Math.Clamp(double.IsFinite(v.Site.DownMinutes) ? v.Site.DownMinutes : 0, LeastDownMinutes, 1440) }).ToList();
        var changes = _rules.Evaluate(new Snapshot(clock.GetUtcNow(), new MachineMetrics(0, 0, 0, [], 0, 0), [], judged.Select(v => v.Status!).ToList()));
        var opened = changes.Opened.Select(p => Describe(p, judged.First(v => Key(v) == p.Key))).ToList();
        desk.Apply(changes with { Opened = [] }, _rules);
        foreach (var problem in opened) desk.Apply(new RuleChanges([problem], []), _rules, FleetLead.Overview(new HubPart(hub, m => m.Name == ServerOf(problem.Key))));
    }

    private sealed record Visit(Member Member, Site Site, WebsiteStatus? Status, string Note = "");

    private async Task<Visit> VisitAsync(Member member, Site site, CancellationToken cancellation)
    {
        if (site.Url.Length > 2000 || !Uri.TryCreate(site.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0) return new Visit(member, site, null, "Its address cannot be used from here.");
        try
        {
            return new Visit(member, site, await _checker.CheckAsync(new WebsiteSettings { Name = $"{member.Name}/{Text.OneLine(site.Name, 100)}", Url = site.Url }, cancellation) with { IsElsewhere = site.IsElsewhere });
        }
        catch (NotPublicException e)
        {
            return new Visit(member, site, null, e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new Visit(member, site, null, "Its address cannot be used from here.");
        }
    }

    /// <summary>People hear of it already: the server is gone, or it found the problem itself and investigates.</summary>
    private static bool IsKnown(Visit visit) => !visit.Member.IsOnline || visit.Site.IsUp == false;

    private static string Name(Visit visit) => visit.Status!.Name;
    private static string Key(Visit visit) => $"{KeyPrefix}{Name(visit)}";

    /// <returns>The server that a problem from here is about, or empty.</returns>
    internal static string ServerOf(string? key) => key?.StartsWith(KeyPrefix, StringComparison.Ordinal) == true ? key[KeyPrefix.Length..].Split('/')[0] : "";
    private static string Reason(WebsiteStatus status) => status.Up ? "" : status.StatusCode is { } code ? $"status {code}" : Text.OneLine(status.Error ?? "no answer", 200);

    private static Problem Describe(Problem problem, Visit visit) => problem with
    {
        Title = $"Website {Text.OneLine(visit.Site.Name, 100)} of {visit.Member.Name} is down for visitors",
        Details = $"{Text.OneLine(visit.Site.Url, 300)} does not work from the network of the hub: {Reason(visit.Status!)}. "
            + (visit.Site.IsElsewhere == true ? $"It is hosted elsewhere. {visit.Member.Name} only watches it."
                : visit.Site.IsUp == true ? $"On the server {visit.Member.Name} itself it works, so the cause is probably on the way: a firewall, DNS, the certificate, or the network of the provider."
                : $"The server {visit.Member.Name} has not reported whether it works there."),
    };
}
