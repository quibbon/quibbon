using System.Globalization;
using System.Text;
using Quibbon.Attacks;
using Quibbon.History;
using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Fleet;

public enum WeekKind
{
    NeedsYou,
    Problem,
    Fix,
    Disk,
    Website,

    /// <summary>Good to know, but no reason to read on.</summary>
    Change,
}

public sealed record WeekLine(WeekKind Kind, string Text);

/// <param name="Problem">Why nothing is known about it, or empty.</param>
public sealed record ServerWeek(string Name, IReadOnlyList<WeekLine> Lines, string Problem = "")
{
    public bool IsFine => Problem.Length == 0 && Lines.All(l => l.Kind == WeekKind.Change);
}

/// <summary>What happened on one server in the last 7 days, from what Quibbon noted anyway. No LLM is asked.</summary>
public static class Week
{
    public static readonly TimeSpan Length = TimeSpan.FromDays(7);
    private const int MostNamed = 4, LongestTitle = 120;

    /// <summary>A disk that is full later than this is a matter for another week.</summary>
    private const double SoonDays = 30;

    public static IReadOnlyList<WeekLine> Of(IReadOnlyList<Incident> incidents, Func<string?, bool> isSilent, bool isDryRun, IReadOnlyList<ServerEvent> events, Trends? trends, string updateNotice, DateTimeOffset now)
    {
        var from = now - Length;
        var lines = new List<WeekLine>();
        void Add(WeekKind kind, string text) => lines.Add(new WeekLine(kind, text));

        var waiting = incidents.Where(i => i.State is IncidentState.NeedsYou or IncidentState.WaitingForApproval && !isSilent(i.RuleKey)).ToList();
        if (waiting.Count > 0) Add(WeekKind.NeedsYou, $"Needs you: {Named(waiting.Select(i => i.Title))}");
        if (updateNotice.Length > 0) Add(WeekKind.NeedsYou, updateNotice);

        var found = incidents.Where(i => i.RuleKey is not null && i.OpenedAt > from).ToLookup(i => i.RuleKey!.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal));
        var problems = found[false].ToList();
        if (problems.Count > 0)
        {
            var solved = problems.Count(i => i is { State: IncidentState.Resolved, IsIgnored: false });
            Add(WeekKind.Problem, $"{Count(problems.Count, "problem")}, {(solved == problems.Count ? problems.Count == 1 ? "solved" : "all solved" : solved == 0 ? "not solved" : $"{solved.ToString(CultureInfo.InvariantCulture)} solved")}: {Named(problems.Select(i => i.Title))}");
        }

        var fixes = incidents.Where(i => (i.ActedAt ?? i.OpenedAt) > from).SelectMany(i => i.Proposals).Where(p => p.State == ProposalState.Succeeded).ToList();
        if (fixes.Count > 0 && !isDryRun) Add(WeekKind.Fix, $"{Count(fixes.Count, "action")} by Quibbon: {Named(fixes.Select(p => p.Preview.Split('\n')[0].TrimEnd('.')))}");

        foreach (var forecast in trends?.Forecasts.Where(f => f.Days <= SoonDays) ?? []) Add(WeekKind.Disk, $"Disk {forecast.Name}: {forecast.Describe()}");
        foreach (var site in (trends?.Hours ?? []).Where(h => h.At > from).SelectMany(h => h.Websites).GroupBy(s => s.Key, s => s.Value, StringComparer.Ordinal))
        {
            var (checks, up) = (site.Sum(s => s.Checks), site.Sum(s => s.Up));
            // Rounded down, because 100% would say that nothing happened.
            if (up < checks) Add(WeekKind.Website, string.Create(CultureInfo.InvariantCulture, $"{site.Key} was up {Math.Floor(10000.0 * up / checks) / 100:0.##}% of the time"));
        }

        if (found[true].Count() is > 0 and var attacks) Add(WeekKind.Change, $"{Count(attacks, "attack")} noticed");
        var (byRules, byAi) = (found.SelectMany(g => g).Count(i => i.IdentifiedBy == IdentifiedBy.Rules), found.SelectMany(g => g).Count(i => i.IdentifiedBy == IdentifiedBy.Ai));
        if (byRules + byAi > 0) Add(WeekKind.Change, string.Create(CultureInfo.InvariantCulture, $"Problems identified by rules: {byRules}, by the AI: {byAi}"));
        var recent = events.Where(e => e.LastAt > from).ToList();
        if (recent.Where(e => e.Kind == EventKind.Update).Sum(e => Math.Max(1, e.Items.Count)) is > 0 and var updates) Add(WeekKind.Change, $"{Count(updates, "package")} updated or installed");
        if (recent.Where(e => e.Kind == EventKind.Start).Sum(e => e.Times) is > 0 and var starts) Add(WeekKind.Change, starts == 1 ? "Restarted once" : $"Restarted {starts.ToString(CultureInfo.InvariantCulture)} times");
        return lines;
    }

    private static string Count(int count, string one) => string.Create(CultureInfo.InvariantCulture, $"{count} {one}{(count == 1 ? "" : "s")}");

    /// <summary>The most frequent first.</summary>
    private static string Named(IEnumerable<string> titles)
    {
        var all = titles.GroupBy(t => Text.OneLine(t, LongestTitle), StringComparer.Ordinal).OrderByDescending(g => g.Count()).ToList();
        var named = string.Join("; ", all.Take(MostNamed).Select(g => g.Count() == 1 ? g.Key : string.Create(CultureInfo.InvariantCulture, $"{g.Key} ({g.Count()} times)")));
        return all.Count > MostNamed ? string.Create(CultureInfo.InvariantCulture, $"{named}; and {all.Count - MostNamed} more") : named;
    }
}

/// <param name="At">In the time zone of this server, such as <c>08:00</c>.</param>
public sealed record WeeklyPlan(bool IsOn, DayOfWeek Day, string At);

/// <summary>Once a week, tells in one message how all servers did. A hub does it for its servers, so they do not do it too.</summary>
public sealed class Weekly : BackgroundService
{
    /// <summary>Older servers do not know the question, and would end the connection.</summary>
    private static readonly Version Since = new(0, 31, 0);

    /// <summary>When this computer was off at the time, the summary still comes on the same day.</summary>
    private static readonly TimeSpan Late = TimeSpan.FromHours(16);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private const int LongestMessage = 3200, LongestPart = 1500, LongestLine = 1000, MostLines = 50;

    private sealed record Kept(WeeklyPlan Plan, DateTimeOffset Last);

    private readonly LocalServer _local;
    private readonly Hub? _hub;
    private readonly string _path;
    private readonly IReadOnlyList<IAnnouncer> _announcers;
    private readonly TimeProvider _clock;
    private readonly ILogger<Weekly> _logger;
    private readonly Lock _lock = new();
    private Kept _kept;

    /// <param name="isOn">Whether it is on until somebody chooses.</param>
    public Weekly(LocalServer local, Hub? hub, bool isOn, string path, IEnumerable<IAnnouncer> announcers, TimeProvider clock, ILogger<Weekly> logger)
    {
        (_local, _hub, _path, _announcers, _clock, _logger) = (local, hub, path, announcers.ToList(), clock, logger);
        var kept = OwnFile.Read<Kept>(path);
        _kept = kept is { Plan: not null } && AutomationSchedule.ParseTime(kept.Plan.At) is not null ? kept : new Kept(new WeeklyPlan(isOn, DayOfWeek.Monday, "08:00"), clock.GetUtcNow());
        if (kept is null) OwnFile.Write(path, _kept);
    }

    public WeeklyPlan Plan
    {
        get
        {
            lock (_lock) return _kept.Plan;
        }
    }

    /// <exception cref="RejectedException">The time is none.</exception>
    public void Change(WeeklyPlan plan)
    {
        if (AutomationSchedule.ParseTime(plan.At) is null) throw new RejectedException("The time must be one such as 08:00.");
        // A time that has just passed is meant for the next week.
        Keep(new Kept(plan, _clock.GetUtcNow()));
    }

    /// <summary>Asks all servers at once. One that does not answer is part of the summary too.</summary>
    public async Task<IReadOnlyList<ServerWeek>> LookAsync(CancellationToken cancellation) =>
        _hub is null ? [await AskAsync(Environment.MachineName, _local, cancellation)] : await Task.WhenAll(_hub.OfTeam.Select(m => AskAsync(m, cancellation)));

    private static Task<ServerWeek> AskAsync(Member member, CancellationToken cancellation)
    {
        var name = member.Name == Hub.Local ? Environment.MachineName : member.Name;
        return !member.IsOnline ? Task.FromResult(new ServerWeek(name, [], "It is not connected."))
            : !Version.TryParse(member.Summary!.Version, out var version) || version < Since ? Task.FromResult(new ServerWeek(name, [], $"Its Quibbon is too old for a summary. Update it to {Since} or newer."))
            : AskAsync(name, member.Server, cancellation);
    }

    private static async Task<ServerWeek> AskAsync(string name, IServer server, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Patience);
        try
        {
            var response = await server.CallAsync(new ServerRequest(ServerOperation.Week), limit.Token);
            return response.IsOk ? new ServerWeek(name, [.. response.Read<List<WeekLine>>().Where(l => l is { Text: not null }).Take(MostLines).Select(l => l with { Text = Text.OneLine(l.Text, LongestLine) })])
                : new ServerWeek(name, [], response.Message is { Length: > 0 } reason ? Text.OneLine(reason, LongestLine) : "It did not answer.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new ServerWeek(name, [], "It did not answer.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new ServerWeek(name, [], "It sent something that this hub does not understand.");
        }
    }

    /// <summary>Sends it to all channels.</summary>
    public async Task SendAsync(CancellationToken cancellation)
    {
        var servers = await LookAsync(cancellation);
        var text = Write(servers, TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone));
        foreach (var announcer in _announcers) announcer.Announce(text, quiet: servers.All(s => s.IsFine));
    }

    internal static string Write(IReadOnlyList<ServerWeek> servers, DateTimeOffset now)
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{(servers.Any(s => s.Problem.Length > 0 || s.Lines.Any(l => l.Kind == WeekKind.NeedsYou)) ? "🟠" : "🟢")} The week from {now - Week.Length:d MMMM} to {now:d MMMM}\n"));
        var fine = servers.Where(s => s.IsFine).Select(s => s.Name).ToList();
        if (fine.Count > 0) text.Append(CultureInfo.InvariantCulture, $"\n{(fine.Count == servers.Count && fine.Count > 1 ? "All servers were fine" : "Nothing went wrong on")}{(fine.Count == servers.Count && fine.Count > 1 ? "" : $" {string.Join(", ", fine)}")}.\n");
        // What needs a person comes first, so that it is not what gets cut off.
        var others = servers.Where(s => !s.IsFine).OrderByDescending(s => s.Lines.Any(l => l.Kind == WeekKind.NeedsYou)).ThenByDescending(s => s.Problem.Length > 0).ToList();
        for (var i = 0; i < others.Count; i++)
        {
            var part = $"\n{others[i].Name}\n{string.Concat(others[i].Lines.Select(l => $"• {l.Text}\n"))}{(others[i].Problem.Length > 0 ? $"• {others[i].Problem}\n" : "")}";
            // So that one server alone does not fill the message.
            if (part.Length > LongestPart) part = $"{Text.Truncate(part, LongestPart)}\n";
            if (text.Length + part.Length > LongestMessage)
            {
                text.Append(CultureInfo.InvariantCulture, $"\nThe dashboard has {others.Count - i} more.");
                break;
            }

            text.Append(part);
        }

        return text.ToString().TrimEnd();
    }

    /// <returns>Whether it is time, and then it is not again until the next week.</returns>
    internal bool TakeDue()
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            var due = LastTime(_kept.Plan, now);
            if (!_kept.Plan.IsOn || _kept.Last >= due || now - due > Late) return false;
            Keep(_kept with { Last = now });
            return true;
        }
    }

    /// <summary>The latest time that is not in the future.</summary>
    private DateTimeOffset LastTime(WeeklyPlan plan, DateTimeOffset now)
    {
        var zone = _clock.LocalTimeZone;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        for (var ago = 0; ; ago++)
        {
            var local = today.AddDays(-ago) + AutomationSchedule.ParseTime(plan.At)!.Value.ToTimeSpan();
            if (local.DayOfWeek != plan.Day) continue;
            // When the clocks go forward, an hour does not exist.
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            var at = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone));
            if (at <= now) return at;
        }
    }

    private void Keep(Kept kept)
    {
        lock (_lock)
        {
            OwnFile.Write(_path, kept);
            _kept = kept;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (TakeDue()) await SendAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "The weekly summary could not be sent");
            }
        }
    }
}
