using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Quibbon.Attacks;
using Quibbon.Platform;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Incidents;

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
/// <param name="Unaided">How often it ended without an action of Quibbon that helped.</param>
public sealed record Lesson(string Key, string Title, int Times, int Unaided, DateTimeOffset FirstAt, DateTimeOffset LastAt, string Cause)
{
    public ImmutableList<TriedFix> Fixes { get; init; } = [];
}

/// <summary>
/// Remembers which action ended which problem, longer than the incidents are kept, and the notes of the people. It gives the LLM something to
/// start from. It allows nothing: an action from here goes through the harness like every other, and never runs without a person.
/// </summary>
public sealed partial class Memory
{
    public const string LessonsTitle = "what helped before", NotesTitle = "Notes from the operator about this server";
    public const int MaxNote = 500;
    internal const int MostFixes = 5;
    private const int MostFound = 5, MostListed = 10;

    private readonly MemorySettings _settings;

    private readonly string? _switchPath;
    private volatile bool _isForAi = true;

    private sealed record Kept(bool IsForAi);

    /// <param name="switchPath">Where <see cref="IsForAi"/> is kept. Null: nowhere.</param>
    public Memory(IMemoryStore store, MemorySettings settings, string? switchPath = null)
    {
        (Store, _settings, _switchPath) = (store, settings, switchPath);
        if (switchPath is not null && OwnFile.Read<Kept>(switchPath) is { } kept) _isForAi = kept.IsForAi;
    }

    /// <summary>
    /// Whether the LLM gets anything from here. If not, Quibbon still remembers, for the people and for the time without an LLM.
    /// </summary>
    public bool IsForAi => _isForAi;

    public void SwitchForAi(bool on)
    {
        if (_switchPath is not null) OwnFile.Write(_switchPath, new Kept(on));
        _isForAi = on;
    }

    /// <summary>Where it is kept. Searching, cleaning, export and import are the same for each.</summary>
    public IMemoryStore Store { get; }

    public IReadOnlyList<OperatorNote> Notes => Store.Content.Notes;

    public IReadOnlyList<Lesson> Lessons => Store.Content.Lessons;

    /// <summary>An attacker comes once, and whether a change of the access was meant is a new question each time.</summary>
    public static bool IsAbout(string? key) => key is not null && !key.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal) && !key.StartsWith($"{WatchResult.KeyPrefix}{SecurityWatch.Name}:", StringComparison.Ordinal) && !key.StartsWith($"{WatchResult.KeyPrefix}{Hardening.Name}:", StringComparison.Ordinal);

    // ---- Notes ----

    /// <param name="incident">The one it was written for. If a rule found it, the note belongs to that problem.</param>
    /// <exception cref="RejectedException">It is empty, too long, or one too many.</exception>
    public OperatorNote AddNote(string text, Incident? incident, string by, DateTimeOffset now)
    {
        text = Text.Clean(text).Trim();
        if (text.Length is 0 or > MaxNote) throw new RejectedException($"A note has at most {MaxNote} characters and is not empty.");
        var note = new OperatorNote(RandomNumberGenerator.GetHexString(8, lowercase: true), text, incident?.RuleKey ?? "", incident?.RuleKey is null ? "" : incident.Title, now, by);
        Store.Change(kept => kept.Notes.Count < _settings.MaxNotes ? kept with { Notes = kept.Notes.Insert(0, note) }
            : throw new RejectedException($"There are {kept.Notes.Count} notes already. Delete one first."));
        return note;
    }

    /// <param name="id">Of a note, or the key of a lesson.</param>
    /// <returns>What it was, or null when it is not there.</returns>
    public string? Forget(string id)
    {
        string? forgotten = null;
        Store.Change(kept =>
        {
            if (kept.Notes.Find(n => n.Id == id) is { } note)
            {
                forgotten = note.Text;
                return kept with { Notes = kept.Notes.Remove(note) };
            }

            if (kept.Lessons.Find(l => l.Key == id) is not { } lesson) return kept;
            forgotten = lesson.Title;
            return kept with { Lessons = kept.Lessons.Remove(lesson) };
        });
        return forgotten;
    }

    /// <summary>The few notes that an investigation starts with. The AI finds the others with <see cref="SearchMemoryProbe"/>.</summary>
    /// <param name="key">The problem at hand, or null for a question or a task, which can be about anything.</param>
    /// <param name="about">The problem or the question in words. What has the same words goes first.</param>
    /// <returns>Notes about this problem, then the others, or an empty text.</returns>
    public string NotesFor(string? key, string about = "")
    {
        var words = WordsOf(about);
        var fitting = Store.Content.Notes.Where(n => key is null || n.About.Length == 0 || n.About == key)
            .OrderByDescending(n => key is not null && n.About == key).ThenByDescending(n => Score(n, words)).ToList();
        var text = new StringBuilder(string.Concat(fitting.Take(_settings.NotesAtStart).Select(n => Line(n, key is null))));
        if (fitting.Count > _settings.NotesAtStart) text.Append(CultureInfo.InvariantCulture, $"({fitting.Count - _settings.NotesAtStart} more notes are not shown here. The check {SearchMemoryProbe.CheckName} finds them.)");
        return text.ToString().TrimEnd();
    }

    private static string Line(OperatorNote note, bool withTitle) => $"- {(withTitle && note.Title.Length > 0 ? $"About \"{Text.OneLine(note.Title, 100)}\": " : "")}{note.Text} ({Day(note.At)})\n";

    // ---- Search of the LLM ----

    /// <summary>What has the most of the words, for the LLM. A person's search is <see cref="IMemoryStore.Search"/>, which wants all of them.</summary>
    public string Find(string text)
    {
        var (content, words) = (Store.Content, WordsOf(text));
        var notes = Best(content.Notes, n => Score(n, words));
        var lessons = Best(content.Lessons, l => Score(l, words));
        var found = new StringBuilder();
        if (notes.Count > 0) found.Append("Notes from the operator:\n").Append(string.Concat(notes.Select(n => Line(n, withTitle: true))));
        foreach (var lesson in lessons) found.Append(CultureInfo.InvariantCulture, $"\nThe problem \"{Text.OneLine(lesson.Title, 200)}\":\n{Describe(lesson)}\n");
        if (found.Length > 0) return found.ToString();

        // Notes can be in another language than the question, so it helps to see what there is.
        found.Append("Nothing has these words.");
        if (content.Notes.Count > 0) found.Append("\nThe newest notes begin like this:\n").Append(string.Concat(content.Notes.Take(MostListed).Select(n => $"- {Text.OneLine(n.Text, 80)}\n")));
        if (content.Lessons.Count > 0) found.Append("\nThese problems were here last:\n").Append(string.Concat(content.Lessons.Take(MostListed).Select(l => $"- {Text.OneLine(l.Title, 80)}\n")));
        return found.ToString();
    }

    private static List<T> Best<T>(IEnumerable<T> all, Func<T, int> score) => all.Select(i => (Item: i, Score: score(i))).Where(i => i.Score > 0).OrderByDescending(i => i.Score).Take(MostFound).Select(i => i.Item).ToList();

    private static HashSet<string> WordsOf(string text) => Word().Matches(text).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static int Score(OperatorNote note, HashSet<string> words) => Score(words, note.Text, note.Title, note.About);

    private static int Score(Lesson lesson, HashSet<string> words) => Score(words, lesson.Title, lesson.Key, lesson.Cause, string.Join('\n', lesson.Fixes.Select(f => f.Preview)));

    private static int Score(HashSet<string> words, params string[] texts) => words.Count(w => texts.Any(t => t.Contains(w, StringComparison.OrdinalIgnoreCase)));

    [GeneratedRegex(@"[\p{L}\p{N}_-]{3,}")]
    private static partial Regex Word();

    // ---- Lessons ----

    /// <summary>Takes over how a problem ended.</summary>
    public void Learn(Incident ended, DateTimeOffset now)
    {
        if (!IsAbout(ended.RuleKey)) return;
        Store.Change(kept =>
        {
            var known = kept.Lessons.Find(l => l.Key == ended.RuleKey);
            var fixes = known?.Fixes ?? [];
            foreach (var tried in ended.Proposals.Where(p => p.Helped is not null))
            {
                var (before, helped) = (fixes.Find(f => f.IsSame(tried)), tried.Helped == true);
                if (before is not null) fixes = fixes.Remove(before);
                fixes = fixes.Add(new TriedFix(tried.Action, tried.Arguments.ToImmutableDictionary(), Text.Truncate(tried.Preview, 500), (before?.Helped ?? 0) + (helped ? 1 : 0), (before?.Failed ?? 0) + (helped ? 0 : 1), helped, now));
            }

            // That it was short says nothing about the cause.
            var cause = ended.Diagnosis is { } diagnosis && !(ended.ByRules is not null && diagnosis.Cause.Length == 0) ? Text.OneLine(diagnosis.Cause.Length > 0 ? diagnosis.Cause : diagnosis.Summary, 400) : known?.Cause ?? "";
            var lesson = new Lesson(ended.RuleKey!, ended.Title, (known?.Times ?? 0) + 1, (known?.Unaided ?? 0) + (ended.Proposals.Any(p => p.Helped == true) ? 0 : 1), known?.FirstAt ?? ended.OpenedAt, now, cause)
            {
                Fixes = fixes.Count > MostFixes ? fixes.RemoveRange(0, fixes.Count - MostFixes) : fixes,
            };
            // What was not seen for a long time says little about the server of today.
            var old = _settings.KeepDays > 0 ? now.AddDays(-_settings.KeepDays) : DateTimeOffset.MinValue;
            return kept with { Lessons = kept.Lessons.RemoveAll(l => l.Key == lesson.Key || l.LastAt < old).Insert(0, lesson) };
        });
    }

    /// <returns>What is known about the problem, for the LLM, or an empty text.</returns>
    public string LessonFor(string? key)
    {
        return Store.Content.Lessons.Find(l => l.Key == key) is { } lesson ? Describe(lesson) : "";
    }

    private static string Describe(Lesson lesson)
    {
        var text = new StringBuilder($"This problem was here {Times(lesson.Times)} before, first on {Day(lesson.FirstAt)}, last on {Day(lesson.LastAt)}.\n");
        if (lesson.Cause.Length > 0) text.Append(CultureInfo.InvariantCulture, $"The cause that was found then: {lesson.Cause}\n");
        foreach (var fix in lesson.Fixes.Reverse())
            text.Append(CultureInfo.InvariantCulture, $"Action {fix.Action}({string.Join(", ", fix.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={Text.OneLine(a.Value, 200)}"))}): the problem was gone after it {Times(fix.Helped)} and still there {Times(fix.Failed)}, last used on {Day(fix.LastAt)}.\n");
        if (lesson.Unaided > 0) text.Append(CultureInfo.InvariantCulture, $"It ended {Times(lesson.Unaided)} without an action of Quibbon: by itself, or because a person did something.\n");
        return text.ToString().TrimEnd();
    }

    /// <summary>What ended the problem the last time that anything did, in the order in which it ran.</summary>
    public IReadOnlyList<TriedFix> LastFixes(string? key)
    {
        var helped = Store.Content.Lessons.Find(l => l.Key == key)?.Fixes.FindAll(f => f.LastHelped) ?? [];
        return helped.FindAll(f => f.LastAt == helped.Max(h => h.LastAt));
    }

    private static string Times(int count) => count == 1 ? "1 time" : $"{count} times";

    private static string Day(DateTimeOffset at) => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
