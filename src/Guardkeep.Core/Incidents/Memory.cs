using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Guardkeep.Attacks;
using Guardkeep.Platform;
using Guardkeep.Security;
using Guardkeep.Watches;

namespace Guardkeep.Incidents;

/// <summary>What a person wants the LLM to know.</summary>
/// <param name="About">The rule that it belongs to, or empty for everything on this server.</param>
/// <param name="Title">The problem in words, when it belongs to one.</param>
public sealed record OperatorNote(string Id, string Text, string About, string Title, DateTimeOffset At, string By);

/// <summary>An action that was tried against a problem.</summary>
/// <param name="LastHelped">Whether the problem was gone after the last time.</param>
public sealed record TriedFix(string Action, ImmutableDictionary<string, string> Arguments, string Preview, int Helped, int Failed, bool LastHelped, DateTimeOffset LastAt)
{
    public bool IsSame(Proposal proposal) => Action == proposal.Action && Arguments.Count == proposal.Arguments.Count && Arguments.All(a => proposal.Arguments.TryGetValue(a.Key, out var value) && value == a.Value);
}

/// <summary>What is known about one problem from the times it was here before.</summary>
/// <param name="Key">The rule that found it.</param>
/// <param name="Cause">What the LLM said the last time. It read logs for that, so it is no more to be trusted than those.</param>
/// <param name="Unaided">How often it ended without an action of Guardkeep that helped.</param>
public sealed record Lesson(string Key, string Title, int Times, int Unaided, DateTimeOffset FirstAt, DateTimeOffset LastAt, string Cause)
{
    public ImmutableList<TriedFix> Fixes { get; init; } = [];
}

/// <summary>
/// Remembers which action ended which problem, longer than the incidents are kept, and the notes of the people. It gives the LLM something to
/// start from. It allows nothing: an action from here goes through the harness like every other, and never runs without a person.
/// </summary>
public sealed class Memory
{
    public const string LessonsTitle = "what helped before", NotesTitle = "Notes from the operator about this server";
    public const int MaxNote = 500;
    private const int MostNotes = 50, MostLessons = 200, MostFixes = 5, MostText = 6000;

    private sealed record Kept(ImmutableList<OperatorNote> Notes, ImmutableList<Lesson> Lessons);

    private readonly Lock _lock = new();
    private readonly string? _path;
    private Kept _kept;

    /// <param name="path">Null: nothing is kept.</param>
    public Memory(string? path)
    {
        _path = path;
        _kept = (path is null ? null : OwnFile.Read<Kept>(path)) is { Notes: not null, Lessons: not null } kept ? kept : new Kept([], []);
    }

    public IReadOnlyList<OperatorNote> Notes => _kept.Notes;

    public IReadOnlyList<Lesson> Lessons => _kept.Lessons;

    /// <summary>An attacker comes once, and whether a change of the access was meant is a new question each time.</summary>
    public static bool IsAbout(string? key) => key is not null && !key.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal) && !key.StartsWith($"{WatchResult.KeyPrefix}{SecurityWatch.Name}:", StringComparison.Ordinal);

    // ---- Notes ----

    /// <param name="incident">The one it was written for. If a rule found it, the note belongs to that problem.</param>
    /// <exception cref="RejectedException">It is empty, too long, or one too many.</exception>
    public OperatorNote AddNote(string text, Incident? incident, string by, DateTimeOffset now)
    {
        text = Text.Clean(text).Trim();
        if (text.Length is 0 or > MaxNote) throw new RejectedException($"A note has at most {MaxNote} characters and is not empty.");
        var note = new OperatorNote(RandomNumberGenerator.GetHexString(8, lowercase: true), text, incident?.RuleKey ?? "", incident?.RuleKey is null ? "" : incident.Title, now, by);
        lock (_lock)
        {
            if (_kept.Notes.Count >= MostNotes) throw new RejectedException($"There are {MostNotes} notes already. Delete one first.");
            Save(_kept with { Notes = _kept.Notes.Insert(0, note) });
        }

        return note;
    }

    /// <param name="id">Of a note, or the key of a lesson.</param>
    /// <returns>What it was, or null when it is not there.</returns>
    public string? Forget(string id)
    {
        lock (_lock)
        {
            if (_kept.Notes.Find(n => n.Id == id) is { } note)
            {
                Save(_kept with { Notes = _kept.Notes.Remove(note) });
                return note.Text;
            }

            if (_kept.Lessons.Find(l => l.Key == id) is not { } lesson) return null;
            Save(_kept with { Lessons = _kept.Lessons.Remove(lesson) });
            return lesson.Title;
        }
    }

    /// <param name="key">The problem at hand, or null for a question or a task, which can be about anything.</param>
    /// <returns>The notes that matter, newest first, or an empty text.</returns>
    public string NotesFor(string? key)
    {
        var text = new StringBuilder();
        foreach (var note in _kept.Notes.Where(n => key is null || n.About.Length == 0 || n.About == key))
        {
            var line = $"- {(key is null && note.Title.Length > 0 ? $"About \"{Text.OneLine(note.Title, 100)}\": " : "")}{note.Text} ({Day(note.At)})\n";
            if (text.Length + line.Length > MostText) break;
            text.Append(line);
        }

        return text.ToString().TrimEnd();
    }

    // ---- Lessons ----

    /// <summary>Takes over how a problem ended.</summary>
    public void Learn(Incident ended, DateTimeOffset now)
    {
        if (!IsAbout(ended.RuleKey)) return;
        lock (_lock)
        {
            var known = _kept.Lessons.Find(l => l.Key == ended.RuleKey);
            var fixes = known?.Fixes ?? [];
            foreach (var tried in ended.Proposals.Where(p => p.Helped is not null))
            {
                var (before, helped) = (fixes.Find(f => f.IsSame(tried)), tried.Helped == true);
                if (before is not null) fixes = fixes.Remove(before);
                fixes = fixes.Add(new TriedFix(tried.Action, tried.Arguments.ToImmutableDictionary(), Text.Truncate(tried.Preview, 500), (before?.Helped ?? 0) + (helped ? 1 : 0), (before?.Failed ?? 0) + (helped ? 0 : 1), helped, now));
            }

            var cause = ended.Diagnosis is { } diagnosis ? Text.OneLine(diagnosis.Cause.Length > 0 ? diagnosis.Cause : diagnosis.Summary, 400) : known?.Cause ?? "";
            var lesson = new Lesson(ended.RuleKey!, ended.Title, (known?.Times ?? 0) + 1, (known?.Unaided ?? 0) + (ended.Proposals.Any(p => p.Helped == true) ? 0 : 1), known?.FirstAt ?? ended.OpenedAt, now, cause)
            {
                Fixes = fixes.Count > MostFixes ? fixes.RemoveRange(0, fixes.Count - MostFixes) : fixes,
            };
            var lessons = (known is null ? _kept.Lessons : _kept.Lessons.Remove(known)).Insert(0, lesson);
            Save(_kept with { Lessons = lessons.Count > MostLessons ? lessons.RemoveRange(MostLessons, lessons.Count - MostLessons) : lessons });
        }
    }

    /// <returns>What is known about the problem, for the LLM, or an empty text.</returns>
    public string LessonFor(string? key)
    {
        if (_kept.Lessons.Find(l => l.Key == key) is not { } lesson) return "";
        var text = new StringBuilder($"This problem was here {Times(lesson.Times)} before, first on {Day(lesson.FirstAt)}, last on {Day(lesson.LastAt)}.\n");
        if (lesson.Cause.Length > 0) text.Append(CultureInfo.InvariantCulture, $"The cause that was found then: {lesson.Cause}\n");
        foreach (var fix in lesson.Fixes.Reverse())
            text.Append(CultureInfo.InvariantCulture, $"Action {fix.Action}({string.Join(", ", fix.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={Text.OneLine(a.Value, 200)}"))}): the problem was gone after it {Times(fix.Helped)} and still there {Times(fix.Failed)}, last used on {Day(fix.LastAt)}.\n");
        if (lesson.Unaided > 0) text.Append(CultureInfo.InvariantCulture, $"It ended {Times(lesson.Unaided)} without an action of Guardkeep: by itself, or because a person did something.\n");
        return text.ToString().TrimEnd();
    }

    /// <summary>What ended the problem the last time that anything did, in the order in which it ran.</summary>
    public IReadOnlyList<TriedFix> LastFixes(string? key)
    {
        var helped = _kept.Lessons.Find(l => l.Key == key)?.Fixes.FindAll(f => f.LastHelped) ?? [];
        return helped.FindAll(f => f.LastAt == helped.Max(h => h.LastAt));
    }

    private static string Times(int count) => count == 1 ? "1 time" : $"{count} times";

    private static string Day(DateTimeOffset at) => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void Save(Kept kept)
    {
        if (_path is not null) OwnFile.Write(_path, kept);
        _kept = kept;
    }
}
