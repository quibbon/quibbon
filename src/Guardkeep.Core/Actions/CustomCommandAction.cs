using System.Text.RegularExpressions;
using Guardkeep.Platform;

namespace Guardkeep.Actions;

/// <summary>An action from the settings: one fixed program. A parameter can only fill a marked place inside an argument, never add one.</summary>
public sealed partial class CustomCommandAction(CustomAction action, IProcessRunner runner) : IServerAction
{
    [GeneratedRegex(@"\{([a-zA-Z0-9_]+)\}")]
    internal static partial Regex Placeholder();

    public string Name => action.Name;
    public string Description => action.Description;
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters { get; } = action.Parameters.Select(p => new Parameter(p.Name, $"{p.Description} (allowed: {p.Allowed})")).ToList();

    internal static string Describe(IEnumerable<string> command) => string.Join(' ', command.Select(p => p.Contains(' ') || p.Length == 0 ? $"\"{p}\"" : p));

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        foreach (var parameter in action.Parameters)
        {
            var value = arguments[parameter.Name];
            if (value.Any(char.IsControl) || !Regex.IsMatch(value, $@"\A(?:{parameter.Allowed})\z", RegexOptions.None, TimeSpan.FromSeconds(2)))
                throw new RejectedException($"'{Text.OneLine(value, 80)}' is not allowed for {parameter.Name}; it must match {parameter.Allowed}");
        }

        var program = action.Command[0];
        var parts = action.Command.Skip(1).Select(a => Placeholder().Replace(a, m => arguments[m.Groups[1].Value])).ToList();
        var preview = $"Run: {Describe(parts.Prepend(program))}";
        return Task.FromResult(new ActionPlan(preview, async token =>
        {
            var result = await runner.RunAsync(program, parts, TimeSpan.FromSeconds(action.TimeoutSeconds), token);
            var output = Text.Truncate(result.Combined, 1000);
            return result.ExitCode == 0 ? $"Done. {output}" : throw new ActionFailedException($"{program} ended with exit code {result.ExitCode}. {output}");
        }));
    }
}
