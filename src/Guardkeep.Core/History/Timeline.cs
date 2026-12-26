using System.Globalization;
using Guardkeep.Platform;

namespace Guardkeep.History;

public enum EventKind
{
    /// <summary>The server itself started.</summary>
    Start,

    /// <summary>Packages, or updates of Windows.</summary>
    Update,
    Service,
    Container,

    /// <summary>Files with settings.</summary>
    Settings,

    /// <summary>Guardkeep did it.</summary>
    Action,
}

/// <summary>Something that changed on the server.</summary>
/// <param name="At">When it began.</param>
public sealed record ServerEvent(DateTimeOffset At, EventKind Kind, string Title)
{
    /// <summary>The packages, files and so on, when there are several.</summary>
    public IReadOnlyList<string> Items { get; init; } = [];

    /// <summary>More than 1 when the same happened again and again.</summary>
    public int Times { get; init; } = 1;

    /// <summary>When it ended, or happened the last time.</summary>
    public DateTimeOffset LastAt { get; init; } = At;
}

/// <summary>Compares one part of the server with how it was before.</summary>
public interface IEventSource
{
    /// <summary>Names the file that keeps how it was.</summary>
    string Name { get; }

    /// <param name="before">What the last look returned as the state. Null the first time.</param>
    /// <exception cref="ProcessFailedException">It cannot be read now. The next look compares with the same state again.</exception>
    Task<Look> LookAsync(string? before, CancellationToken cancellation);
}

public sealed record Look(string State, IReadOnlyList<ServerEvent> Events);

public interface ITimeline
{
    /// <returns>What changed, the oldest first.</returns>
    /// <param name="fresh">Look again first.</param>
    Task<IReadOnlyList<ServerEvent>> ReadAsync(bool fresh, CancellationToken cancellation);
}

/// <summary>Remembers what changed on the server, because a change is the most common cause of a problem.</summary>
/// <param name="folder">Where it keeps its files.</param>
public sealed class Timeline(IEnumerable<IEventSource> sources, string folder, TimeProvider clock, Action<string>? problem = null) : ITimeline, IDisposable
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);
    private const int Most = 500, MostItems = 500;

    /// <summary>One upgrade, or one evening of editing, is one event.</summary>
    private static readonly TimeSpan OneGo = TimeSpan.FromMinutes(10);

    /// <summary>The same again within this time is counted, so that something that crashes every minute does not push everything else out.</summary>
    private static readonly TimeSpan Again = TimeSpan.FromHours(1);
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    private readonly string _path = Path.Combine(folder, "timeline.json");
    private readonly IReadOnlyList<IEventSource> _sources = [.. sources];
    private readonly Dictionary<string, string?> _states = [];
    private readonly Dictionary<string, string> _problems = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private List<ServerEvent>? _events;
    private DateTimeOffset _looked = DateTimeOffset.MinValue;

    public void Dispose() => _gate.Dispose();

    public async Task<IReadOnlyList<ServerEvent>> ReadAsync(bool fresh, CancellationToken cancellation)
    {
        if (fresh) await LookAsync(cancellation);
        lock (_lock) return [.. Events];
    }

    public async Task LookAsync(CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            if ((clock.GetUtcNow() - _looked).Duration() < Fresh) return;
            foreach (var source in _sources) await LookAsync(source, cancellation);
            _looked = clock.GetUtcNow();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task LookAsync(IEventSource source, CancellationToken cancellation)
    {
        var path = Path.Combine(folder, $"timeline-{source.Name}.json");
        try
        {
            if (!_states.TryGetValue(source.Name, out var before)) before = File.Exists(path) ? await File.ReadAllTextAsync(path, cancellation) : null;
            var look = await source.LookAsync(before, cancellation);
            Add(look.Events);
            if (look.State != before) AtomicFile.Write(path, look.State);
            _states[source.Name] = look.State;
            _problems.Remove(source.Name);
        }
        catch (System.Text.Json.JsonException)
        {
            // It starts again, with what is there now as the known state.
            File.Delete(path);
            _states.Remove(source.Name);
        }
        catch (Exception e) when (e is ProcessFailedException or IOException or UnauthorizedAccessException)
        {
            // Said once, and the other sources go on.
            if (_problems.GetValueOrDefault(source.Name) != e.Message) problem?.Invoke($"{source.Name}: {e.Message}");
            _problems[source.Name] = e.Message;
        }
    }

    public void Add(IReadOnlyList<ServerEvent> added)
    {
        if (added.Count == 0) return;
        lock (_lock)
        {
            var all = Events;
            foreach (var one in added.OrderBy(e => e.At)) Put(all, one);
            var oldest = clock.GetUtcNow() - Keep;
            _events = all.Where(e => e.LastAt > oldest).OrderBy(e => e.At).TakeLast(Most).ToList();
            OwnFile.Write(_path, _events);
        }
    }

    private List<ServerEvent> Events => _events ??= OwnFile.Read<List<ServerEvent>>(_path) ?? [];

    private static void Put(List<ServerEvent> all, ServerEvent one)
    {
        var isList = one.Kind is EventKind.Update or EventKind.Settings;
        var at = all.FindLastIndex(e => e.Kind == one.Kind && (isList ? Near(e, one, OneGo) : e.Title == one.Title && Near(e, one, Again)));
        if (at < 0)
        {
            all.Add(one);
            return;
        }

        // The same package or file once more keeps its title.
        var items = all[at].Items.Union(one.Items).ToList();
        var (first, last) = (all[at].At < one.At ? all[at].At : one.At, all[at].LastAt > one.LastAt ? all[at].LastAt : one.LastAt);
        all[at] = isList && items.Count > 1 ? ListOf(one.Kind, first, last, items) : isList ? all[at] with { At = first, LastAt = last } : one with { At = first, LastAt = last, Times = all[at].Times + one.Times };
    }

    private static bool Near(ServerEvent a, ServerEvent b, TimeSpan most) => a.At - b.LastAt < most && b.At - a.LastAt < most;

    /// <summary>One event for several packages or files.</summary>
    /// <param name="items">Each in words, such as "nginx 1.24 → 1.26" or "/etc/hosts changed".</param>
    public static ServerEvent ListOf(EventKind kind, DateTimeOffset first, DateTimeOffset last, IEnumerable<string> items)
    {
        var all = items.Take(MostItems).ToList();
        var title = kind == EventKind.Update ? (all.Count == 1 ? $"Package {all[0]}" : string.Create(CultureInfo.InvariantCulture, $"{all.Count} packages were updated, installed or removed"))
            : all.Count == 1 ? $"File {all[0]}" : string.Create(CultureInfo.InvariantCulture, $"{all.Count} files with settings were changed");
        return new ServerEvent(first, kind, title) { LastAt = last, Items = all };
    }

    /// <summary>Many of the same in one look, such as all containers after an update of Docker, become one event.</summary>
    /// <param name="all">When, which one, and what happened to it, such as "was started again".</param>
    public static IEnumerable<ServerEvent> Group(EventKind kind, IEnumerable<(DateTimeOffset At, string Name, string What)> all)
    {
        var (one, many) = kind == EventKind.Service ? ("Service", "services") : ("Container", "containers");
        foreach (var same in all.GroupBy(e => e.What))
        {
            var list = same.OrderBy(e => e.At).ToList();
            if (list.Count < 4)
            {
                foreach (var e in list) yield return new ServerEvent(e.At, kind, $"{one} {e.Name} {e.What}");
                continue;
            }

            var what = same.Key.StartsWith("was ", StringComparison.Ordinal) ? $"were {same.Key[4..]}" : same.Key;
            yield return new ServerEvent(list[0].At, kind, string.Create(CultureInfo.InvariantCulture, $"{list.Count} {many} {what}")) { LastAt = list[^1].At, Items = [.. list.Select(e => e.Name)] };
        }
    }
}
