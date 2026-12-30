using System.Globalization;
using System.Text;
using Quibbon.Attacks;
using Quibbon.Incidents;
using Quibbon.Updates;

namespace Quibbon.Fleet;

/// <summary>What attackers did to one server in the last 24 hours.</summary>
/// <param name="IsWanted">Its attacks belong into the daily summary: somebody may have switched them off, or wants a message about each.</param>
/// <param name="Open">Still open on the dashboard.</param>
public sealed record AttackDay(bool IsWanted, int Found, int Guessing, int Blocked, int Open)
{
    /// <summary>Who explained them. An older version does not say it.</summary>
    public int ByRules { get; init; }
    public int ByAi { get; init; }

    public static AttackDay Of(IReadOnlyList<Incident> incidents, AlertSwitches switches, DateTimeOffset now)
    {
        var attacks = incidents.Where(i => i.OpenedAt > now.AddDays(-1) && switches.IsCollected(i.RuleKey)).ToList();
        return new AttackDay(switches.IsCollected($"{Attack.KeyPrefix}any"), attacks.Count, attacks.Count(i => i.Title.Contains("password guessing", StringComparison.Ordinal)),
            attacks.Count(i => i.Proposals.Any(p => p.State == ProposalState.Succeeded)), attacks.Count(i => i.State != IncidentState.Resolved))
            { ByRules = attacks.Count(i => i.IdentifiedBy == IdentifiedBy.Rules), ByAi = attacks.Count(i => i.IdentifiedBy == IdentifiedBy.Ai) };
    }
}

/// <summary>One message in the morning about the attacks that needed nobody at once. A public server is attacked all day long.</summary>
public sealed class AttackDigest(LocalServer local, Hub? hub, Told told, IEnumerable<IAnnouncer> announcers, TimeProvider clock, ILogger<AttackDigest> logger) : BackgroundService
{
    private const string Subject = "attack-digest";

    /// <summary>In the time zone of this computer. When it was off then, the summary comes later on the same day.</summary>
    private const int Hour = 8;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        // Not right at the start: the servers of a hub first have to connect.
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await LookAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "The summary of the attacks failed");
            }
        }
    }

    internal async Task LookAsync(CancellationToken cancellation)
    {
        var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), clock.LocalTimeZone);
        var day = now.AddHours(-Hour).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var isFirst = told.Last(Subject) is null;
        // The first one comes on the next morning, not right after the installation.
        if (!told.Tell(Subject, day) || isFirst) return;

        var servers = new List<(string, IServer)> { (Environment.MachineName, local) };
        // The others with messages of their own send their summary themselves.
        servers.AddRange((hub?.OfTeam ?? []).Where(m => m.Name != Hub.Local && m is { IsOnline: true, Summary.AlertsItself: false }).Select(m => (m.Name, m.Server)));
        var days = await Task.WhenAll(servers.Select(async s => (Name: s.Item1, Day: await AskAsync(s.Item2, cancellation))));
        if (Write([.. days.Where(d => d.Day is { IsWanted: true, Found: > 0 }).Select(d => (d.Name, d.Day!))]) is not { } text) return;
        foreach (var announcer in announcers) announcer.Announce(text, quiet: true);
    }

    private static async Task<AttackDay?> AskAsync(IServer server, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Patience);
        try
        {
            var response = await server.CallAsync(new ServerRequest(ServerOperation.AttackDay), limit.Token);
            return response.IsOk ? response.Read<AttackDay>() : null; // An older version does not know the question, and tells of each attack.
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static string? Write(IReadOnlyList<(string Name, AttackDay Day)> servers)
    {
        if (servers.Count == 0) return null;
        var text = new StringBuilder("🟢 Attacks in the last 24 hours\n");
        foreach (var (name, day) in servers)
        {
            var kinds = new[] { (day.Guessing, "guessed passwords"), (day.Found - day.Guessing, "searched or flooded the website") }.Where(k => k.Item1 > 0).Select(k => string.Create(CultureInfo.InvariantCulture, $"{k.Item1} {k.Item2}"));
            text.Append(CultureInfo.InvariantCulture, $"\n{name}: {day.Found} {(day.Found == 1 ? "attacker" : "attackers")}. {string.Join(", ", kinds)}. {(day.Blocked == 0 ? "None was" : $"{day.Blocked} {(day.Blocked == 1 ? "was" : "were")}")} blocked, {day.Open} still open on the dashboard.{(day.ByRules + day.ByAi == 0 ? "" : $" Identified by rules: {day.ByRules}, by the AI: {day.ByAi}.")}");
        }

        return text.Append("\n\nIf somebody signs in after guessing passwords, or gets a secret file, you hear at once.").ToString();
    }
}
