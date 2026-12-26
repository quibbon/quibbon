using System.Text.Json;

namespace Guardkeep.Platform;

/// <summary>A small file of Guardkeep's own data.</summary>
public static class OwnFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <returns>Null when there is none yet. One that cannot be read is put aside, because monitoring must start without it.</returns>
    public static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            File.Move(path, path + ".unreadable", overwrite: true);
            return null;
        }
    }

    public static void Write<T>(string path, T value) => AtomicFile.Write(path, JsonSerializer.Serialize(value, Json));
}
