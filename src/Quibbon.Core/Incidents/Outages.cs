using System.Globalization;
using Quibbon.Actions;
using Quibbon.Llm;
using Quibbon.Rules;

namespace Quibbon.Incidents;

/// <summary>
/// Websites that are down. Most are back within a minute or two, long before an investigation ends, and the same one often goes down again
/// and again. So the rules answer first, and the LLM is asked when they cannot name the reason and the website stays down.
/// </summary>
public sealed partial class IncidentDesk
{
    /// <summary>How long a website may take to come back before the LLM is asked.</summary>
    internal static readonly TimeSpan OutageWait = TimeSpan.FromMinutes(5);

    /// <summary>The same when the LLM has explained such an outage already.</summary>
    internal static readonly TimeSpan RepeatWait = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan Lately = TimeSpan.FromDays(7);

    /// <summary>So often in a week is a pattern.</summary>
    private const int Often = 5;

    /// <summary>What there is to see is collected before the first question.</summary>
    private const int MostOutageSteps = 5;

    private bool RulesForWebsites => rulesFirst?.IsOnForWebsites == true;

    /// <summary>Without an LLM there is nothing to save. And where an action may run without a person, waiting would only delay the repair.</summary>
    private bool IsForRules(Problem problem) => problem.Symptom is not null && RulesForWebsites && model is not NoModel && (problem.Outage is not null || !MayRepairAlone(problem));

    private bool MayRepairAlone(Problem problem) => problem.MayActAlone && !harness.DryRun && model.MayStartActions && harness.Available.Any(a => harness.Mode(a.Name) == ActionMode.Auto);

    private void OpenOutage(Problem problem, string overview)
    {
        var now = clock.GetUtcNow();
        var incident = Create(problem.Key, problem.Title, new Entry(now, EntryKind.Problem, problem.Title, problem.Details)) with { MayActAlone = problem.MayActAlone, Symptom = problem.Symptom };
        if (overview.Length > 0) incident = incident.With(new Entry(now, EntryKind.Check, "overview, when the problem was found", overview));
        var isExplained = true;
        if (problem.Outage is { } outage) incident = incident with { ByRules = outage.Explain(HowOften(problem.Key, 1)) };
        else if (EarlierOf(problem) is { } earlier) incident = incident with { ByRules = Again(earlier, HowOften(problem.Key, 1)), AskAiAt = now + RepeatWait };
        else (incident, isExplained) = ((incident with { State = IncidentState.NeedsYou, AskAiAt = now + OutageWait }).With(Note($"Most outages are short. If the website is still down in {OutageWait.TotalMinutes:0} minutes, the AI looks for the cause.")), false);

        store.Add(incident);
        Notify(incident, "New problem");
        if (isExplained) _plain.Writer.TryWrite(incident.Id);
    }

    /// <summary>What the LLM found the last time for the same error of the same website.</summary>
    private Incident? EarlierOf(Problem problem) => store.All.FirstOrDefault(i => i.RuleKey == problem.Key && i.Symptom == problem.Symptom && i is { Tokens.Answers: > 0, Diagnosis: not null } && i.OpenedAt > clock.GetUtcNow() - Lately);

    private static Diagnosis Again(Incident earlier, string howOften) => earlier.Diagnosis! with
    {
        Summary = string.Create(CultureInfo.InvariantCulture, $"The same outage was here before. On {earlier.OpenedAt:yyyy-MM-dd}, the AI said: {earlier.Diagnosis.Summary}\n\n{howOften} The AI looks again if the website is still down after {RepeatWait.TotalMinutes:0} minutes."),
    };

    /// <param name="more">Of those that are not in the list yet.</param>
    private string HowOften(string key, int more)
    {
        var times = more + store.All.Count(i => i.RuleKey == key && i.OpenedAt > clock.GetUtcNow() - Lately);
        return times == 1 ? "It is the first time in 7 days." : $"It is the {times}{(times % 100 is 11 or 12 or 13 ? "th" : (times % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" })} time in 7 days.";
    }

    /// <summary>A website is back before the LLM was asked. Then this is all there is to say.</summary>
    /// <returns>Its id.</returns>
    private string EndShort(Incident gone)
    {
        store.TryUpdate(gone.Id, i =>
        {
            if (i is not { AskAiAt: not null, Diagnosis: null, ByRules: null, State: IncidentState.NeedsYou }) return null;
            var seconds = (int)(clock.GetUtcNow() - i.OpenedAt).TotalSeconds;
            var often = HowOften(i.RuleKey!, 0);
            var said = new Diagnosis($"The website works again, {(seconds < 120 ? $"{seconds} seconds" : $"{seconds / 60} minutes")} after this problem was opened. {often} The AI was not asked.", "", "low")
            {
                Steps = store.All.Count(o => o.RuleKey == i.RuleKey && o.OpenedAt > clock.GetUtcNow() - Lately) < Often ? []
                    : [new ManualStep("This website goes down again and again, so look at how fast it answers under \"The last 30 days\". If short outages do not matter here, raise its `downMinutes` in the settings.", "")],
            };
            return (i with { ByRules = said, Diagnosis = said }).With(new Entry(clock.GetUtcNow(), EntryKind.Diagnosis, "", said.Describe()));
        });
        return gone.Id;
    }

    private Incident? Explain(Incident incident, Diagnosis said) => store.TryUpdate(incident.Id, i => i.State != IncidentState.Investigating ? null
        : Settle((i with { Diagnosis = said }).With(new Entry(clock.GetUtcNow(), EntryKind.Diagnosis, "", said.Describe()))));

    /// <summary>Asks the LLM when it is time, and notices when the reason becomes known or is another one now.</summary>
    private void FollowOutages(RuleEngine rules)
    {
        foreach (var incident in store.All.Where(i => i is { Symptom: not null, RuleKey: not null, State: IncidentState.NeedsYou or IncidentState.WaitingForApproval } && (i.AskAiAt is not null || i.ByRules is not null)))
        {
            // Not measured now, for example because the server is offline.
            if (rules.Now(incident.RuleKey!) is not { Symptom: { } symptom } problem) continue;
            if (incident.AskAiAt is { } at)
            {
                if (problem.Outage is { } outage && RulesForWebsites)
                    Change(incident, i => i with { State = IncidentState.Queued, ByRules = outage.Explain(HowOften(i.RuleKey!, 0)), Diagnosis = null, AskAiAt = null, Symptom = symptom }, _plain);
                else if (at <= clock.GetUtcNow() || !RulesForWebsites)
                    AskAi(incident, symptom);
            }
            else if (problem.Outage is null && incident.Tokens is null)
                Change(incident, i => (i with { ByRules = null, Diagnosis = null, AskAiAt = clock.GetUtcNow() + OutageWait, Symptom = symptom })
                    .With(Note($"This reason is gone, but the website is still down. {problem.Details} If that is still so in {OutageWait.TotalMinutes:0} minutes, the AI looks for the cause.")), null);
        }
    }

    private void AskAi(Incident incident, string symptom)
    {
        if (TakeInvestigation())
            Change(incident, i => (i with { State = IncidentState.Queued, ByRules = null, Diagnosis = null, AskAiAt = null, Symptom = symptom }).With(Note("The website is still down, so the AI looks for the cause.")), _queue);
        else
        {
            var full = $"Not investigated yet: the limit of {settings.MaxInvestigationsPerHour} automatic investigations per hour is reached.";
            Change(incident, i => i with { AskAiAt = clock.GetUtcNow() + OutageWait, Entries = i.Entries.Any(e => e.Text == full) ? i.Entries : i.Entries.Add(Note(full)) }, null);
        }
    }

    private void Change(Incident incident, Func<Incident, Incident> change, System.Threading.Channels.Channel<string>? queue)
    {
        // A person may have asked, ignored it or approved something in the meantime.
        var changed = store.TryUpdate(incident.Id, i => i.State != incident.State || i.AskAiAt != incident.AskAiAt || i.Proposals.Any(p => p.State == ProposalState.Running) ? null : change(i.ExpirePending()));
        if (changed is not null) queue?.Writer.TryWrite(incident.Id);
    }

    private int StepsFor(Incident incident) => incident.Symptom is not null && RulesForWebsites && !incident.Entries.Any(e => e.Kind == EntryKind.Person) ? Math.Min(settings.MaxSteps, MostOutageSteps) : settings.MaxSteps;
}
