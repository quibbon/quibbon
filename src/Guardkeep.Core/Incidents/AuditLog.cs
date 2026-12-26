using System.Text.Encodings.Web;
using System.Text.Json;

namespace Guardkeep.Incidents;

/// <summary>An append-only file with one JSON object per line: every action, who approved it, and how it ended.</summary>
public sealed class AuditLog(string path, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Lock _lock = new();

    public void Write(string kind, object data)
    {
        var line = JsonSerializer.Serialize(new { at = clock.GetUtcNow(), kind, data }, Json);
        lock (_lock) File.AppendAllText(path, line + "\n");
    }
}
