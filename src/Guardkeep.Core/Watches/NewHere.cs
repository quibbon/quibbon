using System.Text.Json;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>Something that runs here since a while and is not watched.</summary>
/// <param name="Key">As in <see cref="WatchedChange.Remove"/>.</param>
public sealed record NewThing(string Key, string Title, DateTimeOffset At);

/// <summary>Notices what appears on a server, so that a new container does not stay unwatched only because nobody thought of it. Each thing is told once.</summary>
public sealed class NewHere
{
    private const int Most = 2000, MostShown = 20;

    private sealed record Kept(List<string> Seen, List<NewThing> Open);

    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private Kept _kept = new([], []);
    private bool _knows;
    private HashSet<string> _before = [];

    public NewHere(string path, TimeProvider clock)
    {
        (_path, _clock) = (path, clock);
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Kept>(File.ReadAllText(path)) is { Seen: not null, Open: not null } kept) (_kept, _knows) = (kept, true);
        }
        catch (JsonException)
        {
            // Then this starts again, with what is here now as the known things.
        }

    }

    /// <summary>What a person has not decided about yet.</summary>
    public IReadOnlyList<NewThing> Open
    {
        get
        {
            lock (_lock) return [.. _kept.Open];
        }
    }

    /// <param name="found">Without what is watched, or was taken off the list.</param>
    /// <returns>What is new. The first time, that is nothing: what runs already is for the page "Watched".</returns>
    public IReadOnlyList<NewThing> Take(FoundHere found)
    {
        // What could not be read would look new as soon as it can be read.
        if (found.Notes.Count > 0) return [];
        var here = Things(found).DistinctBy(t => t.Key).ToDictionary(t => t.Key, t => t.Title);
        lock (_lock)
        {
            if (!_knows)
            {
                _knows = true;
                Save(new Kept([.. here.Keys], []));
                return [];
            }

            // Something that is gone again a quarter of an hour later was part of an update, or somebody trying something.
            var added = here.Where(t => _before.Contains(t.Key) && !_kept.Seen.Contains(t.Key)).Select(t => new NewThing(t.Key, t.Value, _clock.GetUtcNow())).ToList();
            _before = [.. here.Keys];
            // What is watched by now, or no longer here, needs no decision.
            var open = _kept.Open.Where(t => here.ContainsKey(t.Key)).Concat(added).TakeLast(MostShown).ToList();
            if (added.Count > 0 || open.Count != _kept.Open.Count) Save(new Kept([.. _kept.Seen.Concat(added.Select(t => t.Key)).TakeLast(Most)], open));
            return added;
        }
    }

    /// <summary>After a person decided, one way or the other.</summary>
    public bool Close(string key)
    {
        lock (_lock)
        {
            if (!_kept.Open.Exists(t => t.Key == key)) return false;
            Save(_kept with { Open = [.. _kept.Open.Where(t => t.Key != key)] });
            return true;
        }
    }

    private void Save(Kept kept)
    {
        _kept = kept;
        AtomicFile.Write(_path, JsonSerializer.Serialize(kept));
    }

    private static IEnumerable<NewThing> Things(FoundHere found)
    {
        foreach (var service in found.Services)
            yield return new NewThing(WatchedChange.OfService + service, ServiceNames.IsContainer(service) ? $"A new container is running: {ServiceNames.Plain(service)}" : $"A new service is running: {service}", default);
        foreach (var host in found.Hosts) yield return new NewThing(WatchedChange.OfWebsite + host, $"There is a new website: {host}", default);
        foreach (var kit in found.Kits) yield return new NewThing(WatchedChange.OfKit + kit.Name, $"There is a new application: {kit.Name} ({kit.Kit})", default);
        foreach (var backup in found.Backups) yield return new NewThing(WatchedChange.OfBackup + backup.Backup.Name, $"There is a new folder with backups: {backup.Backup.Path}", default);
    }
}
