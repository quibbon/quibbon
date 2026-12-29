using System.Text.Json;

namespace Quibbon.Platform;

/// <summary>A small file of Quibbon's own data.</summary>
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

    /// <param name="toDisk">See <see cref="AtomicFile.Write"/>.</param>
    /// <param name="onlyOwner">The same.</param>
    public static void Write<T>(string path, T value, bool toDisk = false, bool onlyOwner = false) => AtomicFile.Write(path, JsonSerializer.Serialize(value, Json), toDisk, onlyOwner);
}
