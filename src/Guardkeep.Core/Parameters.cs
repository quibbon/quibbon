using System.Text;

namespace Guardkeep;

/// <summary>One argument of a check or an action. <paramref name="Choices"/> null means free text, which the check or action validates itself.</summary>
public sealed record Parameter(string Name, string Description, IReadOnlyList<string>? Choices = null, bool Required = true);

/// <summary>The request does not fit what is allowed. The message goes back to the LLM and to the operator.</summary>
public sealed class RejectedException(string message) : Exception(message);

/// <summary>The arguments of one request, checked against the declared parameters: nothing unknown, nothing missing, only listed choices.</summary>
public sealed class Arguments
{
    private readonly Dictionary<string, string> _values;

    private Arguments(Dictionary<string, string> values) => _values = values;

    /// <exception cref="RejectedException">The arguments do not fit the parameters.</exception>
    public static Arguments Check(IReadOnlyList<Parameter> parameters, IReadOnlyDictionary<string, string> given)
    {
        var values = new Dictionary<string, string>();
        foreach (var (name, value) in given)
        {
            var parameter = parameters.FirstOrDefault(p => p.Name == name) ?? throw new RejectedException($"There is no parameter '{name}'. Parameters: {(parameters.Count == 0 ? "none" : string.Join(", ", parameters.Select(p => p.Name)))}.");
            if (value.Length == 0 && !parameter.Required) continue;
            if (parameter.Choices is { } choices && !choices.Contains(value)) throw new RejectedException($"'{Text.OneLine(value, 80)}' is not a valid {name}. Choose one of: {string.Join(", ", choices)}.");
            values[name] = value;
        }

        if (parameters.FirstOrDefault(p => p.Required && string.IsNullOrEmpty(values.GetValueOrDefault(p.Name))) is { } missing)
            throw new RejectedException($"The parameter '{missing.Name}' is missing.");
        return new Arguments(values);
    }

    public string this[string name] => _values[name];

    public Dictionary<string, string> ToDictionary() => new(_values);

    public string? Optional(string name) => _values.GetValueOrDefault(name);

    /// <exception cref="RejectedException">Not a whole number within the limits.</exception>
    public int Number(string name, int fallback, int min, int max)
    {
        if (Optional(name) is not { } text) return fallback;
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new RejectedException($"{name} must be a whole number between {min} and {max}.");
        return value;
    }
}

public static class Text
{
    public static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    public static string OneLine(string text, int max) => Truncate(Clean(text).ReplaceLineEndings(" "), max);

    /// <summary>Removes control characters, which could hide text from a person or confuse a terminal. Line breaks and tabs stay.</summary>
    public static string Clean(string text)
    {
        if (!text.Any(IsUnwanted)) return text;
        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
            if (!IsUnwanted(c)) clean.Append(c);
        return clean.ToString();

        static bool IsUnwanted(char c) => (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.0} KB",
        _ => $"{bytes} B",
    };
}
