using System.Collections.Immutable;
using Quibbon.Attacks;
using Quibbon.Llm;

namespace Quibbon.Incidents;

public enum IncidentState
{
    Queued,
    Investigating,
    WaitingForApproval,

    /// <summary>An action ran; the rules now decide whether the problem is really gone.</summary>
    Verifying,

    /// <summary>Quibbon has nothing more to offer by itself.</summary>
    NeedsYou,

    /// <summary>A question from a person was answered and nothing is waiting.</summary>
    Answered,
    Resolved,
}

public enum EntryKind
{
    Problem,
    Person,

    /// <summary>What an automation was told to do.</summary>
    Task,
    Check,
    Rejected,
    Diagnosis,
    Action,
    Note,
}

/// <summary>One line of an incident's history, for people and for the LLM.</summary>
public sealed record Entry(DateTimeOffset At, EntryKind Kind, string Title, string Text);

public enum ProposalState
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Declined,

    /// <summary>Overtaken: the problem went away, or a newer investigation replaced it.</summary>
    Expired,
}

/// <summary>An action the LLM suggested and the harness accepted as allowed. It still has to be approved.</summary>
public sealed record Proposal(string Id, string Action, IReadOnlyDictionary<string, string> Arguments, string Reason, string Preview, string Estimate, ProposalState State = ProposalState.Pending, string? Result = null)
{
    /// <summary>Whether the problem was gone after it. Null: it did not run, or nobody can say.</summary>
    public bool? Helped { get; init; }

    /// <summary>It is offered because it helped before, and no LLM looked at the problem of now. So it never runs without a person.</summary>
    public bool IsRemembered { get; init; }
}

/// <summary>Who found out what a problem is.</summary>
public enum IdentifiedBy
{
    /// <summary>It still waits, or the LLM could not say it.</summary>
    Nobody,

    /// <summary>The LLM was never asked.</summary>
    Rules,

    /// <summary>The LLM answered at least once, also when a person asked it later.</summary>
    Ai,
}

/// <summary>What the LLM used for an incident, over all its answers.</summary>
/// <param name="IsEstimated">A model server that did not say what it used was among them.</param>
public sealed record TokenCount(int Answers = 0, long Input = 0, long Output = 0, bool IsEstimated = false)
{
    // English has about four. Only for showing, so it need not be on the safe side.
    private const int CharactersPerToken = 4;

    public TokenCount Add(TokenCount other) => new(Answers + other.Answers, Input + other.Input, Output + other.Output, IsEstimated || other.IsEstimated);

    public static TokenCount Of(LlmRequest request, LlmAnswer answer)
    {
        var use = answer.Use ?? new TokenUse((request.System.Length + request.Prompt.Length + request.Schema.ToJsonString().Length) / CharactersPerToken, answer.Text.Length / CharactersPerToken);
        return new TokenCount(1, use.Input, use.Output, answer.Use is null);
    }
}

public sealed record Diagnosis(string Summary, string Cause, string Severity)
{
    /// <summary>What a person has to do, because no action of the harness does it.</summary>
    public IReadOnlyList<ManualStep> Steps { get; init; } = [];

    /// <summary>All of it as plain text.</summary>
    public string Describe() => string.Join("\n\n", new[]
    {
        Summary, Cause.Length > 0 ? $"Cause: {Cause}" : "",
        Steps.Count > 0 ? "What to do:\n" + string.Join('\n', Steps.Select((s, i) => $"{i + 1}. {s.Text}{(s.Command.Length > 0 ? $"\n   {s.Command}" : "")}")) : "",
    }.Where(p => p.Length > 0));
}

/// <param name="Command">One line for a terminal, or empty. Quibbon never runs it.</param>
public sealed record ManualStep(string Text, string Command);

/// <param name="RuleKey">The rule that opened it, or null when a person asked.</param>
/// <param name="Boundary">A random word that marks untrusted text in the prompt, so the text cannot pretend to end there.</param>
public sealed record Incident(string Id, string? RuleKey, string Title, DateTimeOffset OpenedAt, string Boundary)
{
    public IncidentState State { get; init; } = IncidentState.Queued;

    /// <summary>On a hub: the client whose servers a question is about. Empty: those of the team.</summary>
    public string Client { get; init; } = "";

    /// <summary>The automation that started it, if one did.</summary>
    public string? Automation { get; init; }

    /// <summary>The routine, if that automation is one. See <see cref="Routine"/>.</summary>
    public string Kind { get; init; } = "";

    /// <summary>People want to hear of this run, also when all is fine.</summary>
    public bool Reports { get; init; }

    /// <summary>Actions in <c>auto</c> mode may run without a person. Never true for a question.</summary>
    public bool MayActAlone { get; init; }

    /// <summary>A finished automation run that found nothing to report.</summary>
    public bool IsQuiet => Automation is not null && State == IncidentState.Answered && Proposals.IsEmpty && Diagnosis is { Severity: "low" };

    /// <summary>It is investigated as soon as the LLM is back. Until then people know that it needs them.</summary>
    public bool WaitsForLlm { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>It was closed although the rule still finds the problem. It is told again only after the problem was gone.</summary>
    public bool IsIgnored { get; init; }

    /// <summary>With <see cref="IsIgnored"/>: no person did that. The attacker was quiet for a while, and the incident is back when the attacker is.</summary>
    public bool IsQuietNow { get; init; }

    /// <summary>Taken off the list of what is done.</summary>
    public bool IsHidden { get; init; }

    /// <summary>The rule does not open another incident for it.</summary>
    public bool HoldsRule => RuleKey is not null && (State != IncidentState.Resolved || IsIgnored);

    public DateTimeOffset? ActedAt { get; init; }
    public Diagnosis? Diagnosis { get; init; }

    /// <summary>Null: no LLM worked on it, or a version before 0.28.0 did.</summary>
    public TokenCount? Tokens { get; init; }

    /// <summary>The rules know what it is, so the LLM is only asked when a person wants that.</summary>
    public KnownAttack? Known { get; init; }

    /// <summary>For a website that is down: the error, to recognise the same outage.</summary>
    public string? Symptom { get; init; }

    /// <summary>When the LLM is asked, if the problem is still there. Until then it may end by itself.</summary>
    public DateTimeOffset? AskAiAt { get; init; }

    public bool MayEndSoon => AskAiAt is not null && Diagnosis is null;

    /// <summary>What the rules say about it, in place of the LLM.</summary>
    public Diagnosis? ByRules { get; init; }

    /// <summary>It was blocked by itself, before anybody looked at it.</summary>
    public bool IsBlockedAtOnce { get; init; }

    /// <summary>Null: no problem, but a question or a task.</summary>
    public IdentifiedBy? IdentifiedBy => RuleKey is null ? null
        : Tokens is { Answers: > 0 } ? Incidents.IdentifiedBy.Ai
        : Known is not null || ByRules is not null || IsBlockedAtOnce || RuleKey.StartsWith(IncidentDesk.NewerImage, StringComparison.Ordinal) ? Incidents.IdentifiedBy.Rules
        : Diagnosis is not null ? Incidents.IdentifiedBy.Ai
        // Before 0.52.0, nothing else said that it was blocked at once.
        : Entries.Any(e => e.Kind == EntryKind.Note && e.Text.StartsWith(IncidentDesk.BlockedAtOnce, StringComparison.Ordinal)) ? Incidents.IdentifiedBy.Rules
        : Incidents.IdentifiedBy.Nobody;

    public ImmutableList<Entry> Entries { get; init; } = [];
    public ImmutableList<Proposal> Proposals { get; init; } = [];

    public Incident With(Entry entry) => this with { Entries = Entries.Add(entry) };

    public Incident With(Proposal proposal) => this with { Proposals = Proposals.Replace(Proposals.First(p => p.Id == proposal.Id), proposal) };

    /// <summary>Says of everything that ran, and was not judged yet, whether the problem was gone after it.</summary>
    public Incident Judge(bool helped) => this with { Proposals = Proposals.Select(p => p is { State: ProposalState.Succeeded, Helped: null } ? p with { Helped = helped } : p).ToImmutableList() };

    public Incident ExpirePending() => this with { Proposals = Proposals.Select(p => p.State == ProposalState.Pending ? p with { State = ProposalState.Expired } : p).ToImmutableList() };
}
