using System.Text.Json;
using System.Text.Json.Nodes;
using Guardkeep.Actions;
using Guardkeep.Incidents;
using Guardkeep.Probes;

namespace Guardkeep.Llm;

public sealed record SuggestedAction(string Action, IReadOnlyDictionary<string, string> Arguments, string Reason);

/// <summary>What the LLM may answer: ask for one more check, or finish with a diagnosis. Nothing else can be expressed.</summary>
public sealed record NextStep(string LookingFor, string? Check, IReadOnlyDictionary<string, string> CheckArguments, string Summary, string Cause, string Severity, IReadOnlyList<SuggestedAction> Actions)
{
    private const int MaxSteps = 8, MaxCommand = 500;

    /// <summary>What a person has to do.</summary>
    public IReadOnlyList<ManualStep> Steps { get; init; } = [];

    private const string None = "none";
    private static readonly string[] Severities = ["low", "medium", "high"];

    /// <summary>One flat shape with everything required, because small local models and strict schema modes both handle that best.</summary>
    /// <param name="mustConclude">Leaves only the diagnosis to choose.</param>
    public static JsonObject Schema(IReadOnlyList<IProbe> checks, IReadOnlyList<IServerAction> actions, bool mustConclude) => Object(new()
    {
        // First on purpose: a small model chooses better when it has just written what it is looking for.
        ["looking_for"] = new JsonObject { ["type"] = "string" },
        ["step"] = Enum(mustConclude ? ["diagnosis"] : ["check", "diagnosis"]),
        ["check"] = Enum(checks.Select(c => c.Name).Append(None)),
        ["check_arguments"] = ArgumentList(),
        ["summary"] = new JsonObject { ["type"] = "string" },
        ["cause"] = new JsonObject { ["type"] = "string" },
        ["steps"] = new JsonObject
        {
            ["type"] = "array",
            ["items"] = Object(new() { ["text"] = new JsonObject { ["type"] = "string" }, ["command"] = new JsonObject { ["type"] = "string" } }),
        },
        ["severity"] = Enum(Severities),
        ["actions"] = new JsonObject
        {
            ["type"] = "array",
            ["items"] = Object(new() { ["action"] = Enum(actions.Select(a => a.Name).DefaultIfEmpty(None)), ["reason"] = new JsonObject { ["type"] = "string" }, ["arguments"] = ArgumentList() }),
        },
    });

    /// <exception cref="FormatException">The answer does not have the agreed shape. The message tells the model what to change.</exception>
    public static NextStep Parse(string answer)
    {
        JsonNode? json;
        try
        {
            // Models without a schema mode like to wrap the object in a code block or a sentence.
            var (start, end) = (answer.IndexOf('{'), answer.LastIndexOf('}'));
            json = start >= 0 && end > start ? JsonNode.Parse(answer[start..(end + 1)]) : throw new FormatException("The answer must be one JSON object.");
        }
        catch (JsonException e)
        {
            throw new FormatException($"The answer is not valid JSON: {e.Message}");
        }

        try
        {
            string Get(string name) => json![name]?.ToString() ?? "";
            var step = Get("step");
            if (step == "check")
                return Get("check") is { Length: > 0 } check and not None
                    ? new NextStep(Text.OneLine(Get("looking_for"), 300), check, ParseArguments(json!["check_arguments"]), "", "", "", [])
                    : throw new FormatException("step is \"check\", so check must name one of the checks.");
            if (step != "diagnosis") throw new FormatException("step must be \"check\" or \"diagnosis\".");
            if (Get("summary").Length == 0) throw new FormatException("A diagnosis needs a summary.");

            var actions = (json!["actions"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(a => a["action"]?.ToString() is { Length: > 0 } and not None)
                .Select(a => new SuggestedAction(a["action"]!.ToString(), ParseArguments(a["arguments"]), Text.OneLine(a["reason"]?.ToString() ?? "", 600))).ToList();
            return new NextStep("", null, new Dictionary<string, string>(), Text.Truncate(Text.Clean(Get("summary")), 3000), Text.Truncate(Text.Clean(Get("cause")), 3000),
                Severities.Contains(Get("severity")) ? Get("severity") : "medium", actions) { Steps = ParseSteps(json!["steps"]) };
        }
        catch (InvalidOperationException)
        {
            throw new FormatException("The answer does not have the agreed fields.");
        }
    }

    private static List<ManualStep> ParseSteps(JsonNode? node)
    {
        var steps = new List<ManualStep>();
        foreach (var item in (node as JsonArray ?? []).Take(MaxSteps))
        {
            // Models without a schema mode may write only the text.
            var map = item as JsonObject;
            var text = Text.Truncate(Text.Clean((map is null ? item : map["text"])?.ToString() ?? "").Trim(), 1000);
            var command = (map?["command"]?.ToString() ?? "").Trim();
            // A person may copy it into a terminal, so it is what it looks like, whole, and does not start by itself. Anything else is only text to read.
            if (command.Length > MaxCommand || command.Any(char.IsControl) || command.EnumerateRunes().Any(AnyCommandAction.IsHidden))
                (text, command) = (Text.Truncate($"{text}\n{Text.Clean(command)}".Trim(), 2000), "");
            if (text.Length > 0 || command.Length > 0) steps.Add(new ManualStep(text, command));
        }

        return steps;
    }

    private static Dictionary<string, string> ParseArguments(JsonNode? node)
    {
        var result = new Dictionary<string, string>();
        // The agreed form is a list of name and value; a plain object is what models without a schema mode tend to write.
        if (node is JsonObject map)
            foreach (var (name, value) in map) result[name] = value?.ToString() ?? "";
        foreach (var item in (node as JsonArray ?? []).OfType<JsonObject>())
            if (item["name"]?.ToString() is { Length: > 0 } name) result[name] = item["value"]?.ToString() ?? "";
        return result;
    }

    private static JsonObject ArgumentList() => new()
    {
        ["type"] = "array",
        ["items"] = Object(new() { ["name"] = new JsonObject { ["type"] = "string" }, ["value"] = new JsonObject { ["type"] = "string" } }),
    };

    private static JsonObject Enum(IEnumerable<string> values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };

    private static JsonObject Object(Dictionary<string, JsonNode> properties) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(properties.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
        ["required"] = new JsonArray(properties.Keys.Select(k => (JsonNode)k).ToArray()),
        ["additionalProperties"] = false,
    };
}
