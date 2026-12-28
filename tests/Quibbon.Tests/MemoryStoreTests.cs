using System.Collections.Immutable;
using System.Text.Json;
using Quibbon.Incidents;

namespace Quibbon.Tests;

/// <summary>What every kind of store must do. For a new one, derive a class from this.</summary>
public abstract class MemoryStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    protected MemorySettings Limits { get; } = new() { MaxNotes = 4, MaxLessons = 3 };

    protected abstract IMemoryStore Open();

    private IMemoryStore _store = null!;

    [SetUp]
    public void OpenStore() => _store = Open();

    private static OperatorNote Note(string id, string text, int daysAgo = 0) => new(id, text, "", "", Now.AddDays(-daysAgo), "ale");

    private static Lesson Lesson(string key, int daysAgo = 0, string cause = "out of memory") => new(key, $"Problem with {key}", 2, 1, Now.AddDays(-100), Now.AddDays(-daysAgo), cause)
    {
        Fixes = [new TriedFix("restart_service", ImmutableDictionary<string, string>.Empty.Add("service", key), $"Restart {key}", 1, 0, true, Now.AddDays(-daysAgo))],
    };

    private void Fill() => _store.Change(_ => new MemoryContent([Note("n1", "Slow on Mondays"), Note("n2", "The disk is old", 40)], [Lesson("service:nginx"), Lesson("service:redis", 50, "disk full")]));

    private static MemoryFile File(ImmutableList<OperatorNote> notes, ImmutableList<Lesson> lessons) => new(MemoryFile.Name, MemoryFile.Newest, Now, "other", notes, lessons);

    private static string Names(MemoryContent content) => string.Join(' ', content.Notes.Select(n => n.Id).Concat(content.Lessons.Select(l => l.Key)));

    [Test]
    public void It_keeps_the_newest_first_and_forgets_the_oldest_problem()
    {
        _store.Change(_ => new MemoryContent([Note("old", "a", 9), Note("new", "b")], [Lesson("a", 4), Lesson("b", 1), Lesson("c", 3), Lesson("d", 2)]));
        Assert.That(Names(_store.Content), Is.EqualTo("new old b d c"));
        Assert.That(_store.Content.Lessons[0].Fixes.Single().Arguments["service"], Is.EqualTo("b"));
    }

    [TestCase("", "", null, "n1 n2 service:nginx service:redis")]
    [TestCase("", "DISK", null, "n2 service:redis")]
    [TestCase("lessons", "restart nginx", null, "service:nginx")]
    [TestCase("notes", "", 30, "n2")]
    [TestCase("", "disk nothing", null, "")]
    public void Search_and_clean_mean_the_same(string kind, string text, int? days, string expected)
    {
        Fill();
        var filter = new MemoryFilter { Kind = kind, Text = text, Before = days is { } d ? Now.AddDays(-d) : null };
        Assert.That(Names(_store.Search(filter)), Is.EqualTo(expected));
        Assert.That(Names(_store.Clean(filter)), Is.EqualTo(expected));
        Assert.That(Names(_store.Search(filter)), Is.Empty);
        Assert.That(_store.Content.Notes.Count + _store.Content.Lessons.Count, Is.EqualTo(4 - expected.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
    }

    [Test]
    public void What_was_exported_can_be_imported_and_a_second_time_changes_nothing()
    {
        Fill();
        var before = JsonSerializer.Serialize(_store.Content);
        var file = JsonSerializer.Deserialize<MemoryFile>(JsonSerializer.Serialize(_store.Export("shop", Now), IncidentStore.Json), IncidentStore.Json)!;
        _store.Clean(new MemoryFilter());
        Assert.That(_store.Import(file, false, Now), Is.EqualTo(new MemoryImport(2, 2, 0)));
        Assert.That(JsonSerializer.Serialize(_store.Content), Is.EqualTo(before));
        // Also as Guardkeep exported it, which was the name before version 0.46.0.
        Assert.That(_store.Import(file with { Format = "guardkeep-memory" }, false, Now), Is.EqualTo(new MemoryImport(0, 0, 4)));
        Assert.That(JsonSerializer.Serialize(_store.Content), Is.EqualTo(before));
    }

    [Test]
    public void An_import_adds_keeps_the_newer_lesson_or_replaces_everything()
    {
        Fill();
        var file = File([Note("n3", "Another")], [Lesson("service:nginx", 5, "older"), Lesson("service:redis", 1, "newer")]);
        Assert.That(_store.Import(file, false, Now), Is.EqualTo(new MemoryImport(1, 1, 1)));
        Assert.That(_store.Content.Lessons.Select(l => l.Cause), Is.EqualTo(new[] { "out of memory", "newer" }));
        Assert.That(_store.Content.Notes, Has.Count.EqualTo(3));

        _store.Import(file, true, Now);
        Assert.That(Names(_store.Content), Is.EqualTo("n3 service:redis service:nginx"));
    }

    [Test]
    public void A_bad_file_is_refused_and_changes_nothing()
    {
        Fill();
        var before = JsonSerializer.Serialize(_store.Content);
        var (note, lesson) = (Note("n9", "x"), Lesson("service:x"));
        MemoryFile[] wrong =
        [
            File([], []) with { Format = "other" }, File([], []) with { Version = 2 }, File(null!, []), File([null!], []), File([], [null!]),
            File([note with { Text = new string('x', 501) }], []), File([note with { Id = "../x" }], []), File([note with { Text = " " }], []),
            File([], [lesson with { Key = "" }]), File([], [lesson with { Times = 0 }]), File([], [lesson with { Fixes = null! }]), File([], [lesson, lesson]),
            File([], [lesson with { Fixes = [lesson.Fixes[0] with { Action = "rm -rf" }] }]), File([], [lesson with { Fixes = [.. Enumerable.Repeat(lesson.Fixes[0], 6)] }]),
            File([.. Enumerable.Range(0, 3).Select(i => Note($"m{i}", $"more {i}"))], []),
        ];
        foreach (var file in wrong) Assert.That(() => _store.Import(file, false, Now), Throws.TypeOf<RejectedException>(), JsonSerializer.Serialize(file));
        Assert.That(JsonSerializer.Serialize(_store.Content), Is.EqualTo(before));
    }

    [Test]
    public void An_import_brings_no_attacks_and_nothing_from_the_future()
    {
        var result = _store.Import(File([], [Lesson("attack:203.0.113.7"), Lesson("watch:security:port:22"), Lesson("service:x", -500)]), false, Now);
        Assert.That(result, Is.EqualTo(new MemoryImport(0, 1, 2)));
        Assert.That(_store.Content.Lessons.Single().LastAt, Is.EqualTo(Now));
    }

    [Test]
    public void Two_things_at_once_lose_nothing()
    {
        Limits.MaxNotes = Limits.MaxLessons = 1000;
        Parallel.For(0, 100, i => _store.Change(c => c with { Notes = c.Notes.Add(Note($"p{i}", $"{i}")) }));
        Assert.That(_store.Content.Notes, Has.Count.EqualTo(100));
    }
}

public class JsonMemoryStoreTests : MemoryStoreTests
{
    private TempFolder _folder = null!;

    protected override IMemoryStore Open()
    {
        _folder = new TempFolder();
        return MemoryStores.Known["json"](Limits, _folder.Path);
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    [Test]
    public void It_is_there_after_a_restart_also_from_the_version_before()
    {
        // As 0.21.0 wrote it.
        File.WriteAllText(Path.Combine(_folder.Path, "memory.json"), """{"notes":[{"id":"aa","text":"Slow","about":"","title":"","at":"2026-12-26T10:00:00+00:00","by":"ale"}],"lessons":[]}""");
        var store = MemoryStores.Known["json"](Limits, _folder.Path);
        Assert.That(store.Content.Notes.Single().Text, Is.EqualTo("Slow"));
        store.Clean(new MemoryFilter());
        Assert.That(MemoryStores.Known["json"](Limits, _folder.Path).Content.Notes, Is.Empty);
    }
}

/// <summary>A second kind, to see that nothing but reading and writing depends on the kind.</summary>
public class SmallestMemoryStoreTests : MemoryStoreTests
{
    private sealed class InRam(MemorySettings settings) : MemoryStore(settings)
    {
        private MemoryContent _content = MemoryContent.Empty;
        protected override MemoryContent Read() => _content;
        protected override void Write(MemoryContent content) => _content = content;
    }

    protected override IMemoryStore Open() => new InRam(Limits);
}
