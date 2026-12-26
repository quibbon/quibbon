using System.Text.Json;
using System.Text.RegularExpressions;
using Guardkeep.Platform;

namespace Guardkeep.Viewer;

/// <summary>The dashboards that this PC opens, by name.</summary>
public sealed partial class ViewerServers
{
    private sealed record Entry(string Name, string Line);

    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly SortedDictionary<string, Peer> _peers = new(StringComparer.Ordinal);

    public ViewerServers(string path)
    {
        _path = path;
        if (!File.Exists(path)) return;
        foreach (var entry in JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [])
            _peers[entry.Name] = Peer.Parse(entry.Line) ?? throw new InvalidDataException($"{path}: '{entry.Line}' is not the line of a server.");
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
            Save();
            return true;
        }
    }

    private void Save() => AtomicFile.Write(_path, JsonSerializer.Serialize(_peers.Select(p => new Entry(p.Key, p.Value.ToString()))));

    // It becomes a part of an address, so there are no dots.
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,40}\z")]
    private static partial Regex Name();
}
