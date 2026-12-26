using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Guardkeep.Actions;

/// <summary>Reads and replaces exactly one value in the text of a configuration file, and leaves the rest as it is.</summary>
public static class ConfigEditor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    /// <exception cref="RejectedException">The value is not there, or not exactly once.</exception>
    public static string Read(AppSetting setting, string text)
    {
        if (setting.JsonPath.Length == 0) return Find(setting, text).Value;
        var (parent, key) = Locate(setting, text);
        return parent[key] is JsonValue value ? value.ToString() : throw new RejectedException($"{setting.JsonPath} is not a single value in {setting.File}.");
    }

    /// <exception cref="RejectedException">The new value is not allowed, or the old one cannot be found.</exception>
    public static string Replace(AppSetting setting, string text, string value)
    {
        CheckAllowed(setting, value);
        if (setting.JsonPath.Length == 0)
        {
            var group = Find(setting, text);
            var changed = string.Concat(text.AsSpan(0, group.Index), value, text.AsSpan(group.Index + group.Length));
            // A value that breaks out of its place would no longer be found as it was written.
            return Find(setting, changed).Value == value ? changed : throw new RejectedException($"'{Text.OneLine(value, 80)}' does not fit in {setting.Name}.");
        }

        var (parent, key) = Locate(setting, text);
        parent[key] = parent[key]!.GetValueKind() switch
        {
            JsonValueKind.Number when decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => JsonValue.Create(number),
            JsonValueKind.True or JsonValueKind.False when bool.TryParse(value, out var flag) => JsonValue.Create(flag),
            JsonValueKind.String => JsonValue.Create(value),
            var kind => throw new RejectedException($"{setting.JsonPath} is a {kind}; '{Text.OneLine(value, 80)}' is not."),
        };
        return parent.Root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static void CheckAllowed(AppSetting setting, string value)
    {
        if (value.Any(char.IsControl) || !Regex.IsMatch(value, $@"\A(?:{setting.Allowed})\z", RegexOptions.None, RegexTimeout))
            throw new RejectedException($"'{Text.OneLine(value, 80)}' is not allowed for {setting.Name}; it must match {setting.Allowed}");
        if (setting.Min is null && setting.Max is null) return;
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || number < (setting.Min ?? double.MinValue) || number > (setting.Max ?? double.MaxValue))
            throw new RejectedException($"{setting.Name} must be a number{(setting.Min is { } min ? $" from {min}" : "")}{(setting.Max is { } max ? $" up to {max}" : "")}.");
    }

    private static Group Find(AppSetting setting, string text)
    {
        var matches = Regex.Matches(text, setting.Match, RegexOptions.Multiline, RegexTimeout);
        return matches.Count == 1 ? matches[0].Groups["value"] : throw new RejectedException($"{setting.Name} was found {matches.Count} times in {setting.File}; it must be there exactly once.");
    }

    private static (JsonObject Parent, string Key) Locate(AppSetting setting, string text)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException e)
        {
            // Comments end up here too. Rewriting the file would lose them, so it is left alone.
            throw new RejectedException($"{setting.File} is not plain JSON: {e.Message}");
        }

        var keys = setting.JsonPath.Split('.');
        foreach (var key in keys[..^1]) node = (node as JsonObject)?[key];
        return node is JsonObject parent && parent[keys[^1]] is not null ? (parent, keys[^1]) : throw new RejectedException($"{setting.JsonPath} is not in {setting.File}.");
    }
}
