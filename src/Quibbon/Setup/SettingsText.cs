using System.Text;
using System.Text.Json;

namespace Quibbon.Setup;

/// <summary>Changes one value in the text of the settings, so that the comments and everything else stay as the administrator wrote them.</summary>
public static class SettingsText
{
    // As the settings are read.
    private static readonly JsonReaderOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <param name="ValueStart">-1: the value is not there.</param>
    /// <param name="Inside">Right after the bracket that opens the section, or the whole when there is no such section.</param>
    private readonly record struct Place(int ValueStart, int ValueEnd, int Inside, bool HasSection, bool IsEmpty);

    /// <returns>The text or the number, or null when it is not there.</returns>
    /// <exception cref="JsonException">This is not JSON.</exception>
    public static string? Get(string text, string section, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var place = Find(bytes, section, name);
        if (place.ValueStart < 0) return null;
        using var value = JsonDocument.Parse(bytes.AsMemory(place.ValueStart..place.ValueEnd));
        return value.RootElement.ToString();
    }

    /// <param name="json">The new value, as JSON.</param>
    /// <exception cref="JsonException">This is not JSON.</exception>
    public static string Set(string text, string section, string name, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var place = Find(bytes, section, name);
        var (from, to, added) = place switch
        {
            { ValueStart: >= 0 } => (place.ValueStart, place.ValueEnd, json),
            { HasSection: true } => (place.Inside, place.Inside, $" \"{name}\": {json}{(place.IsEmpty ? " " : ",")}"),
            _ => (place.Inside, place.Inside, $"\n  \"{section}\": {{ \"{name}\": {json} }}{(place.IsEmpty ? "\n" : ",")}"),
        };
        return Encoding.UTF8.GetString([.. bytes.AsSpan(0, from), .. Encoding.UTF8.GetBytes(added), .. bytes.AsSpan(to)]);
    }

    private static Place Find(byte[] bytes, string section, string name)
    {
        var reader = new Utf8JsonReader(bytes, Options);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException("The settings are not a JSON object.");
        var whole = (int)reader.BytesConsumed;
        var isEmpty = true;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            isEmpty = false;
            // The settings are read without regard to small and capital letters.
            var isSection = string.Equals(reader.GetString(), section, StringComparison.OrdinalIgnoreCase);
            reader.Read();
            if (!isSection)
            {
                reader.Skip();
                continue;
            }

            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException($"{section} is not a JSON object.");
            var inside = (int)reader.BytesConsumed;
            var hasNothing = true;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                hasNothing = false;
                var isWanted = string.Equals(reader.GetString(), name, StringComparison.OrdinalIgnoreCase);
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                if (isWanted) return new Place(start, (int)reader.BytesConsumed, inside, true, false);
            }

            return new Place(-1, -1, inside, true, hasNothing);
        }

        return new Place(-1, -1, whole, false, isEmpty);
    }
}
