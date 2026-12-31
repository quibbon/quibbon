using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Threading.Channels;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Llm;
using Quibbon.Probes;
using Quibbon.Rules;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Incidents;

/// <summary>Tells people about an incident. It must not throw, and must not hold things up.</summary>
public interface INotifier
{
    /// <param name="askApproval">The pending proposals wait for a person, so offer to approve them.</param>
    void Notify(Incident incident, string headline, bool askApproval);

    /// <summary>It keeps a record, so it hears also of problems whose messages are switched off.</summary>
    bool IsRecord => false;
}

/// <summary>What an investigation can look at and propose.</summary>
/// <param name="Subject">Tells the LLM what is looked after, when it is not just this server.</param>
public sealed record Scope(ProbeCatalog Probes, IHarness Harness, Func<string>? Subject);

/// <summary>
/// Takes an incident from the first alert to its end: queue, investigation by the LLM, proposals, approval, action, and the check by the
/// rules whether it helped. Investigations run one at a time, which suits a local model.
/// </summary>
/// <param name="subject">Tells the LLM what is looked after, when it is not just this server.</param>
/// <param name="modelFor">Another LLM for some incidents, or null for the usual one.</param>
/// <param name="memory">Without one, every problem is new.</param>
/// <param name="scopeOf">What some incidents have instead, or null for the usual.</param>
public sealed partial class IncidentDesk(IncidentStore store, ProbeCatalog probes, FirstChecks firstChecks, IHarness harness, ILanguageModel model, LlmSettings settings, IEnumerable<INotifier> notifiers, TimeProvider clock, Func<string>? subject = null, AlertSwitches? switches = null, Memory? memory = null, AutoBlock? autoBlock = null, TokenBook? tokens = null, Func<Incident, ILanguageModel?>? modelFor = null, Func<Incident, Scope?>? scopeOf = null, RulesFirst? rulesFirst = null)
{
    private Scope ScopeOf(Incident incident) => scopeOf?.Invoke(incident) ?? new Scope(probes, harness, subject);

    private static readonly TimeSpan VerifyFor = TimeSpan.FromMinutes(3);

    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();

    /// <summary>Runs of routines that do not wait for the LLM any longer.</summary>
    private readonly Channel<string> _plain = Channel.CreateUnbounded<string>();
    private readonly Queue<DateTimeOffset> _started = [];
    private readonly Lock _automationLock = new();
    private static readonly TimeSpan QuietAfter = TimeSpan.FromHours(3);
    private readonly List<INotifier> _notifiers = notifiers.ToList();

    // ---- What happens from outside ----

    /// <summary>Opens incidents for new problems, resolves those whose problem is gone, and gives up waiting for actions that did not help.</summary>
    /// <param name="overview">The state of the server at that moment, which saves the LLM its first question.</param>
    public void Apply(RuleChanges changes, RuleEngine rules, string overview = "")
    {
        // A person acted on it after the attacker had left, so no rule closes it any more.
        var handled = store.All.Where(i => i is { State: IncidentState.Verifying, RuleKey: { } key } && Attack.IsAnsweredKey(key) && !rules.IsOpen(key)).Select(i => i.RuleKey!);
        foreach (var key in changes.ClosedKeys.Union(handled).ToList())
            if (Attack.IsAnsweredKey(key) && store.FindOpen(key) is { State: not IncidentState.Verifying } leak)
                Append(leak.Id, Note(StaysOpen));
            else if (store.FindOpen(key) is { } gone && Resolve(EndShort(gone), "The problem is gone.") is { } resolved)
            {
                memory?.Learn(resolved, clock.GetUtcNow());
                Notify(resolved, "Resolved");
            }
            else
                foreach (var ignored in store.All.Where(i => i.IsIgnored && i.RuleKey == key)) store.TryUpdate(ignored.Id, i => i with { IsIgnored = false, IsQuietNow = false });

        foreach (var problem in changes.Opened)
        {
            if (Attack.IsAnsweredKey(problem.Key) && store.FindOpen(problem.Key) is { } earlier)
            {
                Append(earlier.Id, new Entry(clock.GetUtcNow(), EntryKind.Problem, problem.Title, problem.Details));
                continue;
            }

            var isBlocked = problem.IsClearAttack && BlocksByItself;
            var known = isBlocked || rulesFirst?.IsOn != false ? problem.Known : null;
            if (IsForRules(problem))
            {
                OpenOutage(problem, overview);
                continue;
            }

            var needsNoLlm = known is not null || problem.ByRules is not null || NeedsNoLlm(problem.Key);
            var allowed = !isBlocked && (needsNoLlm || TakeInvestigation());
            var incident = Create(problem.Key, problem.Title, new Entry(clock.GetUtcNow(), EntryKind.Problem, problem.Title, problem.Details)) with { MayActAlone = problem.MayActAlone, Known = known, IsBlockedAtOnce = isBlocked, Symptom = problem.Symptom, ByRules = problem.ByRules };
            if (overview.Length > 0) incident = incident.With(new Entry(clock.GetUtcNow(), EntryKind.Check, "overview, when the problem was found", overview));
            if (isBlocked)
                incident = (incident with { State = IncidentState.NeedsYou, Diagnosis = known?.Explain() }).With(Note($"{BlockedAtOnce} It is blocked without asking you or the AI, because automatic blocking is on."));
            else if (!allowed)
                incident = (incident with { State = IncidentState.NeedsYou }).With(Note($"Not investigated: the limit of {settings.MaxInvestigationsPerHour} automatic investigations per hour is reached."));
            store.Add(incident);
            Notify(incident, "New problem");
            if (allowed) (needsNoLlm ? _plain : _queue).Writer.TryWrite(incident.Id);
        }

        FollowOutages(rules);
        foreach (var waiting in store.All.Where(i => i is { State: IncidentState.Verifying, RuleKey: not null } && clock.GetUtcNow() - i.ActedAt > VerifyFor && rules.IsOpen(i.RuleKey)))
            if (store.TryUpdate(waiting.Id, i => i.State != IncidentState.Verifying ? null : (i.Judge(helped: false) with { State = IncidentState.NeedsYou }).With(Note("The action ran, but the problem is still there."))) is { } failed)
                Notify(failed, "Still not fixed");

        if (clock.GetUtcNow() - model.AwaySince > LlmAwayException.Patience)
            foreach (var queued in store.All.Where(i => i.State == IncidentState.Queued))
                if (IsRoutineWithoutReport(queued) || RememberedFor(queued).Count > 0) _plain.Writer.TryWrite(queued.Id);
                else if (store.TryUpdate(queued.Id, i => i.State != IncidentState.Queued ? null : (i with { State = IncidentState.NeedsYou, WaitsForLlm = true }).With(Note(LlmAwayException.Explanation))) is { } stuck)
                    Notify(stuck, LlmAwayException.Explanation);
    }

    /// <summary>A person asks something that is not about an open incident.</summary>
    /// <param name="overview">The state at that moment, which saves the LLM its first question.</param>
    /// <param name="client">On a hub, whose servers it is about. Empty: those of the team.</param>
    public Incident Ask(string question, string overview = "", string client = "")
    {
        question = Text.Clean(question).Trim();
        var incident = Create(null, Text.OneLine(question, 80), new Entry(clock.GetUtcNow(), EntryKind.Person, "", question)) with { Client = client };
        if (overview.Length > 0) incident = incident.With(new Entry(clock.GetUtcNow(), EntryKind.Check, "overview, when you asked", overview));
        store.Add(incident);
        _queue.Writer.TryWrite(incident.Id);
        return incident;
    }

    /// <summary>Starts a run of an automation. Proposals that still wait from its earlier runs are replaced by this one.</summary>
    /// <param name="notice">What else its report should mention.</param>
    /// <returns>Null when its last run is not finished.</returns>
    public Incident? Run(AutomationSettings automation, string overview = "", string notice = "")
    {
        lock (_automationLock)
        {
            var earlier = store.All.Where(i => i.Automation == automation.Name).ToList();
            if (earlier.Any(i => i.State is IncidentState.Queued or IncidentState.Investigating || IsStuck(i) || i.Proposals.Any(p => p.State == ProposalState.Running))) return null;
            foreach (var old in earlier.Where(i => i.State == IncidentState.WaitingForApproval))
                store.TryUpdate(old.Id, i => i.Proposals.Any(p => p.State == ProposalState.Running) ? null : Settle(i.ExpirePending().With(Note("A newer run replaced the proposals that were waiting."))));
            // Otherwise an LLM that fails for a week leaves seven runs that seem to need somebody.
            foreach (var old in earlier.Where(i => i.State == IncidentState.NeedsYou))
                store.TryUpdate(old.Id, i => i.State != IncidentState.NeedsYou ? null : Settle(i.With(Note("A newer run took its place."))));

            var incident = Create(null, automation.Name, new Entry(clock.GetUtcNow(), EntryKind.Task, "", Routine.TaskOf(automation))) with
            {
                Automation = automation.Name, Kind = automation.Kind, Reports = automation.Reports, MayActAlone = automation.MayAct,
            };
            if (overview.Length > 0) incident = incident.With(new Entry(clock.GetUtcNow(), EntryKind.Check, "overview, when the run started", overview));
            if (automation.Kind.Length == 0 && Routine.LastReport(earlier, automation) is { } last) incident = incident.With(new Entry(clock.GetUtcNow(), EntryKind.Check, Routine.LastReportTitle, last));
            if (automation.Kind == Routine.Security) incident = incident.With(new Entry(clock.GetUtcNow(), EntryKind.Check, "problems found by the rules of Quibbon", Routine.Recent(store.All, clock.GetUtcNow())));
            if (notice.Length > 0 && automation.Kind == Routine.Security) incident = incident.With(new Entry(clock.GetUtcNow(), EntryKind.Check, "updates of Quibbon", notice));
            store.Add(incident);
            _queue.Writer.TryWrite(incident.Id);
            return incident;
        }
    }

    /// <summary>A person says something about an incident, which starts a new round of investigation.</summary>
    public bool Say(string id, string message)
    {
        var updated = store.TryUpdate(id, i => i.State is IncidentState.Queued or IncidentState.Investigating ? null
            : (i.ExpirePending() with { State = IncidentState.Queued, MayActAlone = false, AskAiAt = null }).With(new Entry(clock.GetUtcNow(), EntryKind.Person, "", Text.Clean(message).Trim())));
        return updated is not null && _queue.Writer.TryWrite(id);
    }

    public bool Decline(string id, string proposalId, string by) => store.TryUpdate(id, i =>
    {
        if (i.Proposals.Find(p => p.Id == proposalId && p.State == ProposalState.Pending) is not { } proposal) return null;
        return Settle(i.With(proposal with { State = ProposalState.Declined }).With(Note($"{by} declined {proposal.Action}.")));
    }) is not null;

    /// <summary>Runs one proposal. Returns null when it is not waiting any more, so a second press does nothing.</summary>
    public async Task<ActionResult?> ApproveAsync(string id, string proposalId, string by, CancellationToken cancellation)
    {
        Proposal? proposal = null;
        var taken = store.TryUpdate(id, i =>
        {
            proposal = i.Proposals.Find(p => p.Id == proposalId && p.State == ProposalState.Pending);
            return proposal is null ? null : i.With(proposal with { State = ProposalState.Running });
        });
        if (taken is null || proposal is null) return null;

        ActionResult result;
        try
        {
            result = await ScopeOf(taken).Harness.ExecuteAsync(proposal.Action, proposal.Arguments, proposal.Preview, ContextOf(taken), by, cancellation);
        }
        catch (Exception e)
        {
            Finish(new ActionResult(false, e is OperationCanceledException ? "Interrupted because Quibbon is stopping. Check the server's state." : $"Unexpected error: {e.Message}"));
            throw;
        }

        Finish(result);
        return result;

        void Finish(ActionResult outcome)
        {
            var updated = store.TryUpdate(id, i =>
            {
                var next = i.With(proposal with { State = outcome.Succeeded ? ProposalState.Succeeded : ProposalState.Failed, Result = outcome.Message })
                    .With(new Entry(clock.GetUtcNow(), EntryKind.Action, $"{proposal.Action}, approved by {by}: {(outcome.Succeeded ? "done" : "failed")}", $"{proposal.Preview}\n{outcome.Message}"));
                if (outcome.Succeeded && !harness.DryRun) next = next with { ActedAt = outcome.DoneAt ?? clock.GetUtcNow() };
                return i.State == IncidentState.Resolved ? next : Settle(next);
            });
            if (updated is not null) Notify(updated, $"{(outcome.Succeeded ? "Action done" : "Action failed")}: {outcome.Message}");
        }
    }

    /// <summary>A person blocks the attacker, whatever the LLM thinks of it, and also when the attack is over. It goes through the harness like any other action.</summary>
    /// <returns>Null when this is no attack, or one from a whole range and only an address is wanted.</returns>
    /// <exception cref="RejectedException">It is not possible, or not now.</exception>
    /// <param name="range">The whole range around it.</param>
    public async Task<ActionResult?> BlockAttackerAsync(string id, string by, bool range, CancellationToken cancellation)
    {
        if (store.Find(id) is not { } incident || (range ? Attack.RangeOf(incident.RuleKey) : Attack.AddressOf(incident.RuleKey)) is not { } source) return null;
        var (action, arguments) = range ? (BlockRangeAction.ActionName, new Dictionary<string, string> { ["range"] = source }) : (BlockAddressAction.ActionName, new Dictionary<string, string> { ["address"] = source });
        // For a range, a person may decide after one address, while the LLM has to see several.
        var choice = new Entry(clock.GetUtcNow(), EntryKind.Check, $"{by} chose what to block", source);
        var plan = await ScopeOf(incident).Harness.PlanAsync(action, arguments, ContextOf(incident.With(choice)), cancellation);
        var proposal = new Proposal(RandomNumberGenerator.GetHexString(8, lowercase: true), action, arguments, $"Chosen by {by}.", plan.Preview, plan.Estimate);
        // The investigation would take back what is added meanwhile.
        if (store.TryUpdate(id, i => i.State is IncidentState.Queued or IncidentState.Investigating ? null : i.With(choice) with { Proposals = i.Proposals.Add(proposal) }) is null) throw new RejectedException("The AI is still looking at this. Try again when it is done.");
        return await ApproveAsync(id, proposal.Id, by, cancellation);
    }

    public Incident? Resolve(string id, string note) => store.TryUpdate(id, i => i.State == IncidentState.Resolved ? null
        : (WasFixed(i) ? i.Judge(helped: true) : i).ExpirePending() with { State = IncidentState.Resolved, ResolvedAt = clock.GetUtcNow(), AskAiAt = null, Entries = i.Entries.Add(Note(note)) });

    /// <summary>A person does not want to see it any more. An action or an investigation that is running is not interrupted.</summary>
    public bool Ignore(string id, string by) => Close(id, $"{by} ignores this. You are told again only if it goes away and comes back.", quiet: false);

    /// <summary>Takes something that is over off the list.</summary>
    public bool Hide(string id) => store.TryUpdate(id, i => i.IsHidden || i.State is not (IncidentState.Resolved or IncidentState.Answered) ? null : i with { IsHidden = true }) is not null;

    /// <summary>Password guessing counts for a day, but nobody has to look at an attacker who left hours ago.</summary>
    public void FollowAttacks(IReadOnlyList<Attack> attacks)
    {
        ExpireOldBlocks(attacks);
        foreach (var attack in attacks.Where(a => !a.GotIn && a.LastAt is not null))
        {
            if (clock.GetUtcNow() - attack.LastAt > QuietAfter)
            {
                if (store.FindOpen(attack.Key) is { State: IncidentState.NeedsYou or IncidentState.WaitingForApproval } open)
                    Close(open.Id, "Nothing came from there for 3 hours, so this is closed. It is back here when the attacker is.", quiet: true);
            }
            else if (store.All.FirstOrDefault(i => i.IsQuietNow && i.RuleKey == attack.Key) is { } quiet)
                store.TryUpdate(quiet.Id, i => !i.IsQuietNow ? null : Settle((i with { IsIgnored = false, IsQuietNow = false, IsHidden = false, ResolvedAt = null }).With(Note("The attacker is back."))));
        }
    }

    /// <summary>The security review runs at night. In the morning, a block that it suggested then is of no use any more, unless the attacker is still there.</summary>
    private void ExpireOldBlocks(IReadOnlyList<Attack> attacks)
    {
        var now = clock.GetUtcNow();
        var active = attacks.Where(a => now - a.LastAt <= QuietAfter).Select(a => BlockList.NetworkOf(a.Source)).ToList();
        bool IsOver(Proposal proposal)
        {
            if (proposal.State != ProposalState.Pending || proposal.Action is not (BlockAddressAction.ActionName or BlockRangeAction.ActionName)) return false;
            var source = BlockList.NetworkOf(proposal.Arguments[proposal.Action == BlockRangeAction.ActionName ? "range" : "address"]);
            return !active.Exists(a => a.Contains(source.BaseAddress) || source.Contains(a.BaseAddress));
        }

        foreach (var run in store.All.Where(i => i is { Automation: not null, State: IncidentState.WaitingForApproval } && now - i.Entries.FindLast(e => e.Kind == EntryKind.Diagnosis)?.At > QuietAfter && i.Proposals.Any(IsOver)))
            store.TryUpdate(run.Id, i => i.State != IncidentState.WaitingForApproval || !i.Proposals.Any(IsOver) ? null
                : Settle((i with { Proposals = i.Proposals.Select(p => IsOver(p) ? p with { State = ProposalState.Expired } : p).ToImmutableList() })
                    .With(Note("Blocks that were suggested here more than 3 hours ago are no longer offered, because no attack from there is going on."))));
    }

    /// <summary>The attacker is gone, but not what the file told them.</summary>
    private const string StaysOpen = "Nothing more came from there lately. This stays open until you have looked at the file, because the attacker may have it. If it was harmless, choose \"Ignore\".";

    private bool BlocksByItself => autoBlock?.IsOn == true && !harness.DryRun && harness.Available.Any(a => a.Name == BlockAddressAction.ActionName);

    /// <summary>Blocks the clear attackers among these for a day, if somebody switched that on. Each only once: who was unblocked by a person since stays so.</summary>
    public async Task BlockClearAsync(IEnumerable<Attack> attacks, CancellationToken cancellation)
    {
        if (!BlocksByItself) return;
        foreach (var attack in attacks.Where(a => a.IsClear))
        {
            if (store.FindOpen(attack.Key) is not { State: IncidentState.NeedsYou or IncidentState.WaitingForApproval } incident) continue;
            var yesterday = clock.GetUtcNow().AddDays(-1);
            if (store.All.Any(i => i.RuleKey == attack.Key && (i.Id == incident.Id || i.ActedAt > yesterday) && i.Proposals.Any(p => p.Action == BlockAddressAction.ActionName && p.State is ProposalState.Succeeded or ProposalState.Failed))) continue;
            if (_refused.Contains(incident.Id)) continue;
            if (!autoBlock!.TryTake()) return;
            try
            {
                await BlockAttackerAsync(incident.Id, AutoBlock.By, range: false, cancellation);
            }
            catch (RejectedException e)
            {
                _refused.Add(incident.Id);
                Append(incident.Id, Note($"It was not blocked: {e.Message}"));
            }
        }
    }

    /// <summary>Incidents whose attacker could not be blocked automatically.</summary>
    private readonly HashSet<string> _refused = [];

    private bool Close(string id, string note, bool quiet) => store.TryUpdate(id, i =>
        i.State is not (IncidentState.NeedsYou or IncidentState.WaitingForApproval or IncidentState.Verifying) || i.Proposals.Any(p => p.State == ProposalState.Running) ? null
            : i.ExpirePending().With(Note(note)) with
            {
                State = i.RuleKey is null ? IncidentState.Answered : IncidentState.Resolved, ResolvedAt = clock.GetUtcNow(), IsIgnored = i.RuleKey is not null, IsQuietNow = quiet, WaitsForLlm = false, AskAiAt = null,
            }) is not null;

    /// <summary>It ended so soon after an action that this was the reason.</summary>
    private bool WasFixed(Incident incident) => incident.ActedAt is { } at && (incident.State == IncidentState.Verifying || clock.GetUtcNow() - at <= VerifyFor);

    // ---- The investigation ----

    /// <summary>Works through the queue until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellation)
    {
        Recover();
        // When one of them ends with an error, so does the other.
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var loops = new[] { InvestigateAllAsync(both.Token), ReportAllAsync(both.Token) };
        await Task.WhenAny(loops);
        await both.CancelAsync();
        await Task.WhenAll(loops);
    }

    private async Task ReportAllAsync(CancellationToken cancellation)
    {
        await foreach (var id in _plain.Reader.ReadAllAsync(cancellation)) await InvestigateAsync(id, cancellation, askLlm: false);
    }

    private async Task InvestigateAllAsync(CancellationToken cancellation)
    {
        await foreach (var id in _queue.Reader.ReadAllAsync(cancellation))
        {
            // Until then it stays in the queue, where the end of the problem still closes it.
            await model.WhenHereAsync(cancellation);
            await InvestigateAsync(id, cancellation);
        }
    }

    internal async Task InvestigateAsync(string id, CancellationToken cancellation, bool askLlm = true)
    {
        if (store.TryUpdate(id, i => i.State == IncidentState.Queued || IsStuck(i) ? i with { State = IncidentState.Investigating, WaitsForLlm = false } : null) is not { } incident) return;
        try
        {
            incident = await DiagnoseAsync(id, askLlm, cancellation);
        }
        catch (LlmException e) when (store.Find(id) is { } run && IsRoutineWithoutReport(run))
        {
            incident = await ReportAsync(run, e is LlmAwayException ? "The hub's LLM cannot be reached." : e.Message, cancellation);
        }
        catch (LlmAwayException e)
        {
            incident = store.TryUpdate(id, i => i.State != IncidentState.Investigating ? null : (i with { State = IncidentState.NeedsYou, WaitsForLlm = true }).With(Note(e.Message)));
            _queue.Writer.TryWrite(id);
        }
        catch (LlmException e)
        {
            incident = store.TryUpdate(id, i => i.State != IncidentState.Investigating ? null : (i with { State = IncidentState.NeedsYou }).With(Note($"The investigation stopped. {e.Message}")));
        }

        if (incident is not null) incident = await OfferToAcceptAsync(incident, cancellation);
        // What helped after the earlier explanation may help again.
        if (incident is { Diagnosis: null } or { ByRules: not null, AskAiAt: not null }) incident = await OfferRememberedAsync(incident, cancellation);
        if (incident is null) return; // Resolved in the meantime.

        // Only a rule, or an automation that is allowed to, may lead to an action without a person. The answer to a question waits.
        var pending = new Queue<Proposal>(incident.Proposals.Where(p => p.State == ProposalState.Pending));
        var automatic = incident.MayActAlone && model.MayStartActions && pending.TryPeek(out var first) && !first.IsRemembered && harness.TryTakeAutomaticRun(first.Action, first.Arguments);
        if (incident.IsQuiet)
        {
            if (incident.Reports) Notify(incident, "Report");
        }
        else
            Notify(incident, pending.Count == 0 ? "Diagnosis" : automatic ? "Diagnosis, acting automatically" : "Waiting for your approval", askApproval: pending.Count > 0 && !automatic);
        while (automatic)
        {
            var result = await ApproveAsync(id, pending.Dequeue().Id, "automatic mode", cancellation);
            automatic = result is { Succeeded: true } && pending.TryPeek(out var next) && !next.IsRemembered && harness.TryTakeAutomaticRun(next.Action, next.Arguments);
        }

        if (pending.Count > 0 && store.Find(id) is { State: IncidentState.WaitingForApproval } left && left.Proposals.All(p => p.State != ProposalState.Running) && left.Entries.Count > incident.Entries.Count)
            Notify(left, "Waiting for your approval", askApproval: true);
    }

    /// <summary>Whether a new account or port, or what the hardening test found, is intended is something only a person knows. So the question is always there, with an LLM or without.</summary>
    private async Task<Incident?> OfferToAcceptAsync(Incident incident, CancellationToken cancellation)
    {
        const string ofAccess = $"{WatchResult.KeyPrefix}{SecurityWatch.Name}:", ofHardening = $"{WatchResult.KeyPrefix}{Hardening.Name}:";
        SuggestedAction? question = incident.RuleKey is not { } key ? null
            : key.StartsWith(ofAccess, StringComparison.Ordinal) ? new SuggestedAction(AcceptChangeAction.ActionName, new Dictionary<string, string> { [AcceptChangeAction.Change] = key[ofAccess.Length..] }, "Approve this only if you made the change yourself or expected it.")
            : key.StartsWith(ofHardening, StringComparison.Ordinal) ? new SuggestedAction(AcceptFindingAction.ActionName, new Dictionary<string, string> { [AcceptFindingAction.Finding] = Hardening.NameOf(key[ofHardening.Length..]) }, "Approve this only if it has to be so on this server. It repairs nothing.") : null;
        if (question is null) return incident;
        var offered = (await PlanAsync(harness, [question], ContextOf(incident), cancellation)).Proposals;
        if (offered.Count == 0) return incident;
        return store.TryUpdate(incident.Id, i =>
        {
            if (i.State is IncidentState.Resolved or IncidentState.Queued or IncidentState.Investigating) return null;
            var with = i.Proposals.Any(p => p.State == ProposalState.Pending && p.Preview == offered[0].Preview) ? i : i with { Proposals = i.Proposals.AddRange(offered) };
            // It still waits for the LLM.
            return IsStuck(with) ? with : Settle(with);
        });
    }

    /// <summary>The key of problems about newer images begins like this.</summary>
    internal const string NewerImage = $"{WatchResult.KeyPrefix}{ImageWatch.Name}:";

    /// <summary>There is nothing to find out about a newer image, so it costs no tokens. Questions of a person still go to the LLM.</summary>
    private static bool NeedsNoLlm(string ruleKey) => ruleKey.StartsWith(NewerImage, StringComparison.Ordinal);

    /// <summary>How the note begins on an attacker who is blocked before anybody looks.</summary>
    internal const string BlockedAtOnce = "This is clearly an attack.";

    /// <summary>The rules explain an attack in which the attacker got nothing, and suggest whom to block. A person decides, as with the LLM.</summary>
    private async Task<Incident?> ExplainAsync(Incident incident, KnownAttack known, CancellationToken cancellation)
    {
        // The harness wants to see the addresses of a range. They come from the rules, not from a text in a log.
        if (known.Neighbours.Count > 0 && store.TryUpdate(incident.Id, i => i.With(new Entry(clock.GetUtcNow(), EntryKind.Check, "attackers of the same range", string.Join('\n', known.Neighbours.Prepend(known.Source))))) is { } more) incident = more;
        var isRange = known.Neighbours.Count > 0 || known.Source.Contains('/', StringComparison.Ordinal);
        List<SuggestedAction> choices = [];
        if (known.IsWorthBlocking && isRange) choices.Add(new SuggestedAction(BlockRangeAction.ActionName, new Dictionary<string, string> { ["range"] = Attack.RangeOf(incident.RuleKey) ?? known.Source }, "Several addresses of this range attack. Others who use an address of it are locked out too."));
        if (known.IsWorthBlocking && !known.Source.Contains('/', StringComparison.Ordinal)) choices.Add(new SuggestedAction(BlockAddressAction.ActionName, new Dictionary<string, string> { ["address"] = known.Source }, "It attacks this server and got nothing so far."));

        // The address alone only when the range is not possible, for example because it has a protected address.
        List<Proposal> proposals = [];
        foreach (var choice in choices.Where(c => ScopeOf(incident).Harness.Available.Any(a => a.Name == c.Action)))
            if ((proposals = (await PlanAsync(ScopeOf(incident).Harness, [choice], ContextOf(incident), cancellation)).Proposals).Count > 0) break;

        var diagnosis = known.Explain();
        return store.TryUpdate(incident.Id, i => i.State != IncidentState.Investigating ? null
            : Settle((i with { Diagnosis = diagnosis, Proposals = i.Proposals.AddRange(proposals) }).With(new Entry(clock.GetUtcNow(), EntryKind.Diagnosis, "", diagnosis.Describe()))));
    }

    private async Task<Incident?> OfferUpdateAsync(Incident incident, string key, CancellationToken cancellation)
    {
        var container = key[NewerImage.Length..];
        var (proposals, rejections) = await PlanAsync(harness, [new SuggestedAction(UpdateContainerAction.ActionName, new Dictionary<string, string> { [UpdateContainerAction.Container] = container }, "The publisher offers a newer image.")], ContextOf(incident), cancellation);
        var diagnosis = new Diagnosis(incident.Entries.First(e => e.Kind == EntryKind.Problem).Text, "", "low")
        {
            Steps = rejections.Count == 0 ? [] : [new ManualStep($"Quibbon cannot update it. {string.Join(' ', rejections)} To hear no more about its image, add {container} to monitor.containers.ignoreImages in the settings.", "")],
        };
        return store.TryUpdate(incident.Id, i => i.State != IncidentState.Investigating ? null
            : Settle((i with { Diagnosis = diagnosis, Proposals = i.Proposals.AddRange(proposals) }).With(new Entry(clock.GetUtcNow(), EntryKind.Diagnosis, "", diagnosis.Describe()))));
    }

    /// <summary>What ended this problem before and can be done again just like that.</summary>
    private List<TriedFix> RememberedFor(Incident incident)
    {
        if (memory is null || incident.RuleKey is null) return [];
        var repeatable = harness.Available.Where(a => a.IsRepeatable).Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var tried = incident.Proposals.Where(p => p.Helped == false || p.State is ProposalState.Failed or ProposalState.Declined).ToList();
        return memory.LastFixes(incident.RuleKey).Where(f => repeatable.Contains(f.Action) && !tried.Exists(f.IsSame)).ToList();
    }

    /// <summary>Without a diagnosis, what helped the last time is still better than nothing. A person decides whether it fits.</summary>
    private async Task<Incident?> OfferRememberedAsync(Incident incident, CancellationToken cancellation)
    {
        var fixes = RememberedFor(incident);
        if (fixes.Count == 0) return incident;
        var suggestions = fixes.Select(f => new SuggestedAction(f.Action, f.Arguments, $"The last time, this problem was gone after it. In all, it helped {f.Helped} of {f.Helped + f.Failed} times. No AI has looked at the problem of now, so check whether it fits.")).ToList();
        var offered = (await PlanAsync(harness, suggestions, ContextOf(incident), cancellation)).Proposals;
        if (offered.Count == 0) return incident;
        return store.TryUpdate(incident.Id, i =>
        {
            if (i.State is IncidentState.Resolved or IncidentState.Queued or IncidentState.Investigating) return null;
            var added = offered.Where(o => !i.Proposals.Any(p => p.State == ProposalState.Pending && p.Preview == o.Preview)).Select(o => o with { IsRemembered = true });
            var with = i with { Proposals = i.Proposals.AddRange(added) };
            return IsStuck(with) ? with : Settle(with);
        });
    }

    /// <summary>Puts what is known from before at the beginning of an investigation, once.</summary>
    private void Remember(string id)
    {
        if (memory is not { IsForAi: true } || store.Find(id) is not { } incident) return;
        if (!incident.Entries.Any(e => e.Title == Memory.NotesTitle) && memory.NotesFor(incident.RuleKey, incident.Title) is { Length: > 0 } notes)
            Append(id, new Entry(clock.GetUtcNow(), EntryKind.Note, Memory.NotesTitle, notes));
        if (!incident.Entries.Any(e => e.Title == Memory.LessonsTitle) && memory.LessonFor(incident.RuleKey) is { Length: > 0 } lesson)
            Append(id, new Entry(clock.GetUtcNow(), EntryKind.Check, Memory.LessonsTitle, lesson));
    }

    private async Task<Incident?> DiagnoseAsync(string id, bool askLlm, CancellationToken cancellation)
    {
        if (store.Find(id) is not { } about) return null;
        if (about is { Known: { } attack, Diagnosis: null } && !about.Entries.Any(e => e.Kind == EntryKind.Person)) return await ExplainAsync(about, attack, cancellation);
        if (about is { ByRules: { } said, Diagnosis: null } && !about.Entries.Any(e => e.Kind == EntryKind.Person)) return Explain(about, said);
        // For all of the investigation, also when a person joins it later.
        var scope = ScopeOf(about);
        var (checks, actions) = (scope.Probes.All, scope.Harness.Available);
        var system = Prompt.System(checks, actions, scope.Subject?.Invoke());
        // The server's state is a moment old at most, so the same check again would only cost time. Small models like to go in circles.
        var done = new HashSet<string>();
        var circling = false;
        Remember(id);
        if (store.Find(id) is { Diagnosis: null, RuleKey: { } rule })
            foreach (var (check, arguments) in firstChecks.For(rule))
            {
                done.Add(Describe(check, arguments));
                Append(id, await CheckAsync(scope, check, arguments, "", cancellation));
            }

        if (store.Find(id) is { RuleKey: { } key, Diagnosis: null } newer && NeedsNoLlm(key) && !newer.Entries.Any(e => e.Kind == EntryKind.Person)) return await OfferUpdateAsync(newer, key, cancellation);
        if (store.Find(id) is { } routine && IsRoutineWithoutReport(routine)) await CollectAsync(routine, done, cancellation);
        if (!askLlm) throw new LlmAwayException();

        var told = new HashSet<string>(StringComparer.Ordinal);
        var most = StepsFor(about);
        for (var left = most; left > 0; left--)
        {
            if (store.Find(id) is not { State: IncidentState.Investigating } incident) return null;
            var mustConclude = left == 1 || circling;
            var schema = NextStep.Schema(checks, actions, mustConclude);
            var its = modelFor?.Invoke(incident) ?? model;
            var request = new LlmRequest(system, Prompt.History(incident, mustConclude, Prompt.RoomFor(its.ContextTokens, system, schema)), schema) { IsLast = mustConclude, Owner = incident.Client };
            var answer = await its.AnswerAsync(request, cancellation);
            var use = TokenCount.Of(request, answer);
            tokens?.Add(use);
            store.TryUpdate(id, i => i with { Tokens = (i.Tokens ?? new TokenCount()).Add(use) });

            NextStep step;
            try
            {
                step = NextStep.Parse(answer.Text);
            }
            catch (FormatException e)
            {
                Append(id, new Entry(clock.GetUtcNow(), EntryKind.Rejected, "", e.Message));
                continue;
            }

            if (step.Check is { } check)
            {
                // Small models often invent a filter. The check only reads, so it does no harm to show all, and refusing would cost another answer.
                var known = checks.FirstOrDefault(p => p.Name == check)?.Parameters;
                var arguments = step.CheckArguments.Where(a => known is null || known.Any(p => p.Name == a.Key)).ToDictionary();
                var unknown = arguments.Count < step.CheckArguments.Count;
                var description = Describe(check, arguments);
                circling = !done.Add(description);
                // The names come from the LLM, so they must not get into what counts as evidence.
                var note = unknown ? NoteOnParameter : "";
                if (circling)
                {
                    Append(id, new Entry(clock.GetUtcNow(), EntryKind.Rejected, "", $"{note}{(unknown ? "y" : "Y")}ou already have the result of {description}."));
                    continue;
                }

                var result = await CheckAsync(scope, check, arguments, step.LookingFor, cancellation);
                Append(id, unknown && result.Kind == EntryKind.Check ? result with { Text = $"({note}this is all of it.)\n{result.Text}" } : result);
                continue;
            }

            var (proposals, rejections) = await PlanAsync(scope.Harness, step.Actions, ContextOf(incident), cancellation);
            // Who hears the same twice and does not change it will not do so the third time. The rest of the answer counts then.
            var news = rejections.Where(told.Add).ToList();
            if (left > 1 && news.Count > 0)
            {
                Append(id, new Entry(clock.GetUtcNow(), EntryKind.Rejected, "", string.Join('\n', rejections)));
                continue;
            }

            var diagnosis = new Diagnosis(step.Summary, step.Cause, step.Severity) { Steps = step.Steps };
            return store.TryUpdate(id, i => i.State != IncidentState.Investigating ? null
                : Settle((i with { Diagnosis = diagnosis, Proposals = Overtaken(i.Proposals).AddRange(proposals) })
                    .With(new Entry(clock.GetUtcNow(), EntryKind.Diagnosis, "", diagnosis.Describe()))));
        }

        throw new LlmException($"The model gave no diagnosis within {most} steps.");
    }

    /// <summary>The facts of a routine. After a restart of Quibbon, those that are there already are not collected again.</summary>
    private async Task CollectAsync(Incident run, HashSet<string> done, CancellationToken cancellation)
    {
        foreach (var (check, arguments) in firstChecks.ForRoutine(run.Kind))
        {
            var description = Describe(check, arguments);
            if (done.Add(description) && !run.Entries.Any(e => e.Kind == EntryKind.Check && e.Title == description)) Append(run.Id, await CheckAsync(ScopeOf(run), check, arguments, "", cancellation));
        }

        const string title = "what cleaning up would free";
        if (run.Kind != Routine.Cleanup || run.Entries.Any(e => e.Title == title)) return;
        var cleanups = await CleanupsAsync(run, cancellation);
        Append(run.Id, new Entry(clock.GetUtcNow(), EntryKind.Check, title, cleanups.Count == 0 ? "No cleanup target has files to delete now." : string.Join('\n', cleanups.Select(c => $"Can be cleaned: {c.Arguments[Routine.CleanTarget]}, {c.Estimate}"))));
    }

    /// <summary>A proposal for each cleanup target that has something to delete.</summary>
    private async Task<List<Proposal>> CleanupsAsync(Incident run, CancellationToken cancellation)
    {
        var targets = harness.Available.FirstOrDefault(a => a.Name == Routine.CleanAction)?.Parameters.First(p => p.Name == Routine.CleanTarget).Choices ?? [];
        var suggestions = targets.Select(t => new SuggestedAction(Routine.CleanAction, new Dictionary<string, string> { [Routine.CleanTarget] = t }, "The settings list this as safe to clean.")).ToList();
        return (await PlanAsync(harness, suggestions, ContextOf(run), cancellation)).Proposals;
    }

    /// <summary>Ends a run of a routine without the LLM: with the facts, and with the cleanups that the settings know.</summary>
    private async Task<Incident?> ReportAsync(Incident run, string why, CancellationToken cancellation)
    {
        var proposals = run.Kind == Routine.Cleanup ? await CleanupsAsync(run, cancellation) : [];
        var note = $"These are only the numbers, because no LLM looked at them. {why}";
        return store.TryUpdate(run.Id, i => i.State != IncidentState.Investigating ? null
            : Settle((i with { Diagnosis = new Diagnosis($"{Routine.Report(i)}\n{note}", "", "low"), Proposals = i.Proposals.AddRange(proposals) })
                .With(new Entry(clock.GetUtcNow(), EntryKind.Diagnosis, "", $"{Routine.Report(i)}\n\n{note}"))));
    }

    private async Task<Entry> CheckAsync(Scope scope, string check, IReadOnlyDictionary<string, string> arguments, string lookingFor, CancellationToken cancellation)
    {
        try
        {
            var output = await scope.Probes.RunAsync(check, arguments, cancellation);
            return new Entry(clock.GetUtcNow(), EntryKind.Check, $"{Describe(check, arguments)}{(lookingFor.Length > 0 ? $", to find out: {lookingFor}" : "")}", output);
        }
        catch (RejectedException e)
        {
            return new Entry(clock.GetUtcNow(), EntryKind.Rejected, "", e.Message);
        }
    }

    private static async Task<(List<Proposal> Proposals, List<string> Rejections)> PlanAsync(IHarness by, IReadOnlyList<SuggestedAction> suggestions, ActionContext context, CancellationToken cancellation)
    {
        var proposals = new List<Proposal>();
        var rejections = new List<string>();
        foreach (var suggestion in suggestions)
        {
            try
            {
                var plan = await by.PlanAsync(suggestion.Action, suggestion.Arguments, context, cancellation);
                if (proposals.Any(p => p.Preview == plan.Preview)) continue;
                proposals.Add(new Proposal(RandomNumberGenerator.GetHexString(8, lowercase: true), suggestion.Action, suggestion.Arguments, suggestion.Reason, plan.Preview, plan.Estimate));
            }
            catch (RejectedException e)
            {
                rejections.Add($"Action {Text.OneLine(suggestion.Action, 60)}: {e.Message}");
            }
        }

        return (proposals, rejections);
    }

    // ---- Small pieces ----

    private static string Describe(string check, IReadOnlyDictionary<string, string> arguments) =>
        $"{Text.OneLine(check, 60)}({string.Join(", ", arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{Text.OneLine(a.Key, 30)}={Text.OneLine(a.Value, 60)}"))})";

    private static bool IsStuck(Incident incident) => incident is { State: IncidentState.NeedsYou, WaitsForLlm: true };

    /// <summary>It can end without the LLM. A later question about it cannot.</summary>
    private static bool IsRoutineWithoutReport(Incident incident) => incident is { Kind.Length: > 0, Diagnosis: null };

    /// <summary>The state that fits what is left to do.</summary>
    private static Incident Settle(Incident incident) => incident with
    {
        State = incident.Proposals.Any(p => p.State is ProposalState.Pending or ProposalState.Running) ? IncidentState.WaitingForApproval
            : incident.RuleKey is null ? IncidentState.Answered
            : incident.Proposals.LastOrDefault(p => p.State is ProposalState.Succeeded or ProposalState.Failed) is { State: ProposalState.Succeeded } && incident.ActedAt is not null ? IncidentState.Verifying
            : IncidentState.NeedsYou,
    };

    /// <summary>What was only offered from memory gives way to what the LLM says now.</summary>
    private static ImmutableList<Proposal> Overtaken(ImmutableList<Proposal> proposals) =>
        proposals.Select(p => p is { State: ProposalState.Pending, IsRemembered: true } ? p with { State = ProposalState.Expired } : p).ToImmutableList();

    private const string NoteOnParameter = "This check has no such parameter, so ";

    /// <summary>How the one line begins that may stand before the result of a check.</summary>
    public const string NoSuchParameter = $"({NoteOnParameter}";

    /// <summary>Only what the checks show now is evidence, not what was so the last time.</summary>
    internal static ActionContext ContextOf(Incident incident) => new(
    [
        // The title of an attack names the attacker, and nothing in it was written by a stranger.
        .. incident.RuleKey?.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal) == true ? [incident.Title] : Array.Empty<string>(),
        .. incident.Entries.Where(e => e.Kind == EntryKind.Check && e.Title is not (Memory.LessonsTitle or Routine.LastReportTitle) && !e.Title.StartsWith(SearchMemoryProbe.CheckName, StringComparison.Ordinal)).Select(e => e.Text),
    ]);

    private void Append(string id, Entry entry) => store.TryUpdate(id, i => i.With(entry));

    private Entry Note(string text) => new(clock.GetUtcNow(), EntryKind.Note, "", text);

    private Incident Create(string? ruleKey, string title, Entry first) =>
        new Incident(RandomNumberGenerator.GetHexString(8, lowercase: true), ruleKey, title, clock.GetUtcNow(), RandomNumberGenerator.GetHexString(12, lowercase: true)).With(first);

    private bool TakeInvestigation()
    {
        var now = clock.GetUtcNow();
        while (_started.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromHours(1)) _started.Dequeue();
        if (_started.Count >= settings.MaxInvestigationsPerHour) return false;
        _started.Enqueue(now);
        return true;
    }

    /// <summary>Picks up what a stop of Quibbon interrupted. An action that was running is never repeated by itself.</summary>
    private void Recover()
    {
        foreach (var incident in store.All)
        {
            if (incident.Proposals.Any(p => p.State == ProposalState.Running))
                store.TryUpdate(incident.Id, i => Settle(i with
                {
                    Proposals = i.Proposals.Select(p => p.State == ProposalState.Running ? p with { State = ProposalState.Failed, Result = "Quibbon stopped while this was running. Check the server's state." } : p).ToImmutableList(),
                }));
            if (IsStuck(incident)) _queue.Writer.TryWrite(incident.Id);
            if (incident.State is IncidentState.Queued or IncidentState.Investigating && store.TryUpdate(incident.Id, i => i with { State = IncidentState.Queued }) is not null)
                (incident is { Known: not null, Diagnosis: null } or { ByRules: not null, Diagnosis: null } ? _plain : _queue).Writer.TryWrite(incident.Id);
        }
    }

    private void Notify(Incident incident, string headline, bool askApproval = false)
    {
        var silent = switches?.IsSilent(incident.RuleKey) == true;
        foreach (var notifier in _notifiers.Where(n => !silent || n.IsRecord)) notifier.Notify(incident, headline, askApproval);
    }
}
