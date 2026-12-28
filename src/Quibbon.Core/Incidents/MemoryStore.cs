using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Quibbon.Platform;

namespace Quibbon.Incidents;

/// <summary>Everything that is remembered, newest first.</summary>
public sealed record MemoryContent(ImmutableList<OperatorNote> Notes, ImmutableList<Lesson> Lessons)
{
    public static MemoryContent Empty { get; } = new([], []);
}

/// <summary>Which part of the memory is meant. What is left out does not count, so an empty one means everything.</summary>
public sealed record MemoryFilter
{
    public const string NotesOnly = "notes", LessonsOnly = "lessons";

    /// <summary><see cref="NotesOnly"/>, <see cref="LessonsOnly"/>, or empty for both.</summary>
    public string Kind { get; init; } = "";

    /// <summary>Every word must be somewhere in it.</summary>
    public string Text { get; init; } = "";

    /// <summary>Only what was written, or seen for the last time, before this.</summary>
    public DateTimeOffset? Before { get; init; }
}

/// <summary>The memory as a file that another Quibbon, or another kind of store, can read.</summary>
public sealed record MemoryFile(string Format, int Version, DateTimeOffset At, string Server, ImmutableList<OperatorNote> Notes, ImmutableList<Lesson> Lessons)
{
    public const string Name = "quibbon-memory";

    /// <summary>From before version 0.46.0, when Quibbon was called Guardkeep. The content is the same.</summary>
    internal const string FormerName = "guardkeep-memory";
    public const int Newest = 1;
}

/// <param name="Skipped">What was here already, or is never remembered.</param>
public sealed record MemoryImport(int Notes, int Lessons, int Skipped);

/// <summary>
/// Where the memory is kept. Every kind of store can do all of this. To write one, derive from <see cref="MemoryStore"/>, which needs only
/// reading and writing, and add it to <see cref="MemoryStores.Known"/>. The tests in MemoryStoreTests say what it must do.
/// </summary>
public interface IMemoryStore
{
    MemoryContent Content { get; }

    MemoryContent Search(MemoryFilter filter);

    /// <summary>Changes the content in one step, so that nothing is lost when two things happen at once.</summary>
    /// <exception cref="IOException">It could not be kept. Then everything is as before.</exception>
    void Change(Func<MemoryContent, MemoryContent> change);

    /// <summary>Forgets all that the filter names.</summary>
    /// <returns>What it was.</returns>
    MemoryContent Clean(MemoryFilter filter);

    MemoryFile Export(string server, DateTimeOffset now);

    /// <param name="replace">Forget what is here. Otherwise both are put together, and of two lessons about the same problem the newer one stays.</param>
    /// <exception cref="RejectedException">This is not such a file, or it does not fit. Then everything is as before.</exception>
    MemoryImport Import(MemoryFile file, bool replace, DateTimeOffset now);
}

/// <summary>All that the kinds of stores have in common. One with an index of its own, such as a database, can override the search.</summary>
public abstract partial class MemoryStore(MemorySettings settings) : IMemoryStore
{
    private const int MostText = 300, MostArguments = 20, MostArgument = 4000;

    private readonly Lock _lock = new();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex Plain();

    /// <summary>Is called often, so it should not go to a disk or a network each time.</summary>
    protected abstract MemoryContent Read();

    /// <exception cref="IOException">It could not be kept.</exception>
    protected abstract void Write(MemoryContent content);

    public MemoryContent Content => Read();

    public virtual MemoryContent Search(MemoryFilter filter)
    {
        var (content, matches) = (Read(), Matcher(filter));
        return new MemoryContent(content.Notes.FindAll(n => matches(n)), content.Lessons.FindAll(l => matches(l)));
    }

    public void Change(Func<MemoryContent, MemoryContent> change)
    {
        lock (_lock)
        {
            var before = Read();
            var after = change(before);
            if (after == before) return;
            var lessons = after.Lessons.OrderByDescending(l => l.LastAt).Take(settings.MaxLessons).ToImmutableList();
            Write(new MemoryContent([.. after.Notes.OrderByDescending(n => n.At)], lessons));
        }
    }

    public MemoryContent Clean(MemoryFilter filter)
    {
        var gone = MemoryContent.Empty;
        Change(content =>
        {
            gone = Search(filter);
            return gone.Notes.IsEmpty && gone.Lessons.IsEmpty ? content : new MemoryContent(content.Notes.RemoveRange(gone.Notes), content.Lessons.RemoveRange(gone.Lessons));
        });
        return gone;
    }

    public MemoryFile Export(string server, DateTimeOffset now)
    {
        var content = Read();
        return new MemoryFile(MemoryFile.Name, MemoryFile.Newest, now, server, content.Notes, content.Lessons);
    }

    public MemoryImport Import(MemoryFile file, bool replace, DateTimeOffset now)
    {
        if (file is not { Format: MemoryFile.Name or MemoryFile.FormerName, Notes: not null, Lessons: not null }) throw new RejectedException("This is not a memory that Quibbon exported.");
        if (file.Version != MemoryFile.Newest) throw new RejectedException($"This memory has version {file.Version}, and this Quibbon knows version {MemoryFile.Newest}.");
        var notes = file.Notes.Select(n => Checked(n, now)).ToList();
        // An attack or a change of the access is a new question each time, also when a file says otherwise.
        var lessons = file.Lessons.Select(l => Checked(l, now)).Where(l => Memory.IsAbout(l.Key)).ToList();
        if (lessons.DistinctBy(l => l.Key).Count() != lessons.Count) throw new RejectedException("The file names a problem twice.");
        var result = new MemoryImport(0, 0, 0);
        Change(content =>
        {
            var old = replace ? MemoryContent.Empty : content;
            var newNotes = new List<OperatorNote>();
            foreach (var note in notes)
                if (!old.Notes.Concat(newNotes).Any(n => n.Id == note.Id || (n.Text == note.Text && n.About == note.About))) newNotes.Add(note);
            var newLessons = lessons.Where(l => old.Lessons.Find(o => o.Key == l.Key) is not { } known || known.LastAt < l.LastAt).ToList();
            if (old.Notes.Count + newNotes.Count > settings.MaxNotes) throw new RejectedException($"There would be {old.Notes.Count + newNotes.Count} notes, and {settings.MaxNotes} are allowed (memory.maxNotes).");
            result = new MemoryImport(newNotes.Count, newLessons.Count, file.Notes.Count + file.Lessons.Count - newNotes.Count - newLessons.Count);
            return new MemoryContent(old.Notes.AddRange(newNotes), old.Lessons.RemoveAll(o => newLessons.Exists(l => l.Key == o.Key)).AddRange(newLessons));
        });
        return result;
    }

    private static Func<object, bool> Matcher(MemoryFilter filter)
    {
        var words = filter.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return item =>
        {
            var (kind, at, text) = item switch
            {
                OperatorNote n => (MemoryFilter.NotesOnly, n.At, $"{n.Text}\n{n.Title}\n{n.About}\n{n.By}"),
                Lesson l => (MemoryFilter.LessonsOnly, l.LastAt, $"{l.Title}\n{l.Key}\n{l.Cause}\n{string.Join('\n', l.Fixes.Select(f => $"{f.Action}\n{f.Preview}"))}"),
                _ => throw new ArgumentException("Neither a note nor a lesson.", nameof(item)),
            };
            return (filter.Kind.Length == 0 || filter.Kind == kind) && (filter.Before is not { } before || at < before) && words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        };
    }

    // ---- What comes from a file may have been changed by anybody. ----

    private static OperatorNote Checked(OperatorNote? note, DateTimeOffset now)
    {
        if (note is not { Id: not null, Text: not null, About: not null, Title: not null, By: not null }) throw Incomplete();
        var text = Text.Clean(note.Text).Trim();
        if (text.Length is 0 or > Memory.MaxNote || !Plain().IsMatch(note.Id)) throw Incomplete();
        return new OperatorNote(note.Id, text, Short(note.About), Short(note.Title), Past(note.At, now), Text.OneLine(note.By, 100));
    }

    private static Lesson Checked(Lesson? lesson, DateTimeOffset now)
    {
        if (lesson is not { Key.Length: > 0 and <= MostText, Title.Length: > 0, Cause: not null, Fixes: not null, Times: >= 1, Unaided: >= 0 } || lesson.Key != Short(lesson.Key)) throw Incomplete();
        if (lesson.Fixes.Count > Memory.MostFixes) throw Incomplete();
        foreach (var fix in lesson.Fixes)
            if (fix is not { Action: not null, Arguments: not null, Preview: not null, Helped: >= 0, Failed: >= 0 } || !Plain().IsMatch(fix.Action) || fix.Arguments.Count > MostArguments
                || fix.Arguments.Any(a => !Plain().IsMatch(a.Key) || a.Value is not { Length: <= MostArgument })) throw Incomplete();
        return lesson with
        {
            Title = Short(lesson.Title), Cause = Text.OneLine(lesson.Cause, 400), FirstAt = Past(lesson.FirstAt, now), LastAt = Past(lesson.LastAt, now),
            Fixes = lesson.Fixes.ConvertAll(f => f with { Preview = Text.Truncate(Text.Clean(f.Preview), 500), LastAt = Past(f.LastAt, now) }),
        };
    }

    private static string Short(string text) => Text.OneLine(text, MostText);

    private static DateTimeOffset Past(DateTimeOffset at, DateTimeOffset now) => at > now ? now : at;

    private static RejectedException Incomplete() => new("A note or a lesson in this file is not complete, or too long.");
}

/// <summary>One JSON file, which a person can also read.</summary>
public sealed class JsonMemoryStore(string path, MemorySettings settings) : MemoryStore(settings)
{
    private MemoryContent _content = OwnFile.Read<MemoryContent>(path) is { Notes: not null, Lessons: not null } kept ? kept : MemoryContent.Empty;

    protected override MemoryContent Read() => _content;

    protected override void Write(MemoryContent content)
    {
        OwnFile.Write(path, content);
        _content = content;
    }
}

public static class MemoryStores
{
    /// <summary>Nothing is remembered.</summary>
    public const string None = "none";

    /// <summary>The kinds of stores, by their name in the settings. Each gets the data folder of Quibbon.</summary>
    public static IReadOnlyDictionary<string, Func<MemorySettings, string, IMemoryStore>> Known { get; } = new Dictionary<string, Func<MemorySettings, string, IMemoryStore>>
    {
        ["json"] = (settings, data) => new JsonMemoryStore(Path.Combine(data, "memory.json"), settings),
    };
}
