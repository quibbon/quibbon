using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quibbon.Platform;

namespace Quibbon.Incidents;

/// <summary>The incidents, in memory and in one JSON file. Each change goes through <see cref="TryUpdate"/>, so two people cannot approve twice.</summary>
public sealed class IncidentStore
{
    private const int Keep = 200;
    private const int KeepPerAutomation = 20;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private readonly Lock _lock = new();
    private readonly string _path;
    private ImmutableDictionary<string, Incident> _incidents;

    public IncidentStore(string path)
    {
        _path = path;
        _incidents = (File.Exists(path) ? JsonSerializer.Deserialize<List<Incident>>(File.ReadAllText(path), Json) ?? [] : []).ToImmutableDictionary(i => i.Id);
    }

    /// <summary>What it was before (null: it is new) and what it is now. The next change waits until this is done.</summary>
    public Action<Incident?, Incident>? Changed { get; set; }

    public IReadOnlyList<Incident> All => _incidents.Values.OrderByDescending(i => i.OpenedAt).ToList();

    public Incident? Find(string id) => _incidents.GetValueOrDefault(id);

    public Incident? FindOpen(string ruleKey) => _incidents.Values.FirstOrDefault(i => i.RuleKey == ruleKey && i.State != IncidentState.Resolved);

    public void Add(Incident incident)
    {
        lock (_lock)
        {
            _incidents = _incidents.SetItem(incident.Id, incident);
            foreach (var old in All.Where(i => i.State is IncidentState.Resolved or IncidentState.Answered).Skip(Keep)) _incidents = _incidents.Remove(old.Id);
            if (incident.Automation is not null)
                foreach (var old in All.Where(i => i.Automation == incident.Automation && i.State == IncidentState.Answered).Skip(KeepPerAutomation)) _incidents = _incidents.Remove(old.Id);
            Save();
            Changed?.Invoke(null, incident);
        }
    }

    /// <summary>Applies a change in one step. The function returns null when the change no longer makes sense.</summary>
    /// <returns>The changed incident, or null when nothing was changed.</returns>
    public Incident? TryUpdate(string id, Func<Incident, Incident?> change)
    {
        lock (_lock)
        {
            if (Find(id) is not { } incident || change(incident) is not { } changed) return null;
            _incidents = _incidents.SetItem(id, changed);
            Save();
            Changed?.Invoke(incident, changed);
            return changed;
        }
    }

    private void Save() => AtomicFile.Write(_path, JsonSerializer.Serialize(All, Json));
}
