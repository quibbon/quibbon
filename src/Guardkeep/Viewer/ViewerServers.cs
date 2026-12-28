using System.Text.Json;
using System.Text.RegularExpressions;
using Guardkeep.Platform;

namespace Guardkeep.Viewer;

/// <summary>The dashboards that this PC opens, by name.</summary>
public sealed partial class ViewerServers
{
    /// <param name="Hub">The id of the hub that the person chose for it.</param>
    private sealed record Entry(string Name, string Line, string? Hub = null);

    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly SortedDictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _hubs = [];

    public ViewerServers(string path)
    {
        _path = path;
        if (!File.Exists(path)) return;
        foreach (var entry in JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [])
        {
            _peers[entry.Name] = Peer.Parse(entry.Line) ?? throw new InvalidDataException($"{path}: '{entry.Line}' is not the line of a server.");
            if (entry.Hub is not null) _hubs[entry.Name] = entry.Hub;
        }
    }

    public IReadOnlyList<KeyValuePair<string, Peer>> All
    {
        get
        {
            lock (_lock) return [.. _peers];
        }
    }

    public Peer? Find(string name)
    {
        lock (_lock) return _peers.GetValueOrDefault(name);
    }

    /// <summary>The hub that the person chose for a server, as long as this PC knows it. A server that only says it is the hub does not count.</summary>
    public KeyValuePair<string, Peer>? HubOf(string name)
    {
        lock (_lock)
        {
            if (!_hubs.TryGetValue(name, out var id)) return null;
            var found = _peers.Where(p => p.Key != name && p.Value.Id == id).ToList();
            return found.Count > 0 ? found[0] : null;
        }
    }

    public bool SetHub(string name, string hub)
    {
        lock (_lock)
        {
            if (name == hub || !_peers.ContainsKey(name) || !_peers.TryGetValue(hub, out var peer)) return false;
            _hubs[name] = peer.Id;
            Save();
            return true;
        }
    }

    /// <returns>Why it cannot be added, or null when it was.</returns>
    public string? Add(string name, string line)
    {
        if (!Name().IsMatch(name)) return "This name cannot be used. Small letters, digits and dashes are fine.";
        if (Peer.Parse(line) is not { HasAddress: true } peer) return "This is not the line that the server showed. It has an address, a slash and an id of 64 characters.";
        lock (_lock)
        {
            if (!_peers.TryAdd(name, peer)) return "There is already a server with this name.";
            Save();
            return null;
        }
    }

    public bool Remove(string name)
    {
        lock (_lock)
        {
            if (!_peers.Remove(name)) return false;
            _hubs.Remove(name);
            Save();
            return true;
        }
    }

    private void Save() => AtomicFile.Write(_path, JsonSerializer.Serialize(_peers.Select(p => new Entry(p.Key, p.Value.ToString(), _hubs.GetValueOrDefault(p.Key)))));

    // It becomes a part of an address, so there are no dots.
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,40}\z")]
    private static partial Regex Name();
}
