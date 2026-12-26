using System.Text.Json;
using Guardkeep.Platform;

namespace Guardkeep.Updates;

/// <summary>What people were already told, so that a restart does not repeat it and does not lose what came in the meantime.</summary>
public sealed class Told(string path)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _last = Load(path);

    public string? Last(string subject)
    {
        lock (_lock) return _last.GetValueOrDefault(subject);
    }

    /// <returns>Whether this is news.</returns>
    public bool Tell(string subject, string what)
    {
        lock (_lock)
        {
            if (_last.GetValueOrDefault(subject) == what) return false;
            _last[subject] = what;
            AtomicFile.Write(path, JsonSerializer.Serialize(_last));
            return true;
        }
    }

    private static Dictionary<string, string> Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (JsonException)
        {
            // At worst, something is told twice.
            return [];
        }
    }
}
