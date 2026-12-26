using System.Globalization;
using System.Text;
using Guardkeep.Platform;

namespace Guardkeep.Actions;

/// <summary>
/// Runs any command that the LLM writes. It exists only when an administrator switched it on in the settings of this server. The
/// approval of the exact text is the only thing between a mistake, or a trick in a log, and the server, so nothing here may shorten,
/// hide or change that text.
/// </summary>
public sealed class AnyCommandAction(AnyCommandSettings settings, FreeRunner runner) : IServerAction
{
    public const string ActionName = "run_command";
    private const int MaxLength = 4000;

    public string Name => ActionName;
    public string Description => $"Runs any command in {(OperatingSystem.IsWindows() ? "PowerShell" : "sh")}. Only for what no other action can do. A person reads every character before it runs, so keep it short and to one purpose, without passwords. It cannot answer questions.";
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new("command", "The complete command")];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var command = arguments["command"].ReplaceLineEndings("\n").Trim();
        if (command.Length is 0 or > MaxLength) throw new RejectedException($"The command must have 1 to {MaxLength} characters.");
        // A person must be able to see all of it.
        if (command.EnumerateRunes().FirstOrDefault(IsHidden) is { Value: not 0 } hidden) throw new RejectedException($"The command contains the invisible or unusual character U+{hidden.Value:X4}. Use plain text.");

        var account = settings.RunAs.Length > 0 ? settings.RunAs : OperatingSystem.IsWindows() ? "the system account" : "root";
        return Task.FromResult(new ActionPlan($"Run this command as {account}. Guardkeep does not know what it does, so read all of it:\n{command}", async token =>
        {
            var run = OperatingSystem.IsWindows()
                ? new[] { "powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) }
                : ["/bin/sh", "-c", command];
            var result = await runner.RunAsync(settings.RunAs, run, TimeSpan.FromSeconds(settings.TimeoutSeconds), token);
            var output = result.Combined is { Length: > 3000 } text ? $"{text[..1000]}\n… (shortened) …\n{text[^2000..]}" : result.Combined;
            return result.ExitCode == 0 ? $"Done. {output}" : throw new ActionFailedException($"The command ended with exit code {result.ExitCode}. {output}");
        }));
    }

    /// <summary>Other spaces and letters that look like Latin ones are refused too, except in what is clearly text, such as é or ñ.</summary>
    internal static bool IsHidden(Rune rune) => rune.Value is not '\n' and not '\t' && Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate => true,
        UnicodeCategory.SpaceSeparator => rune.Value != ' ',
        _ => rune.Value > 0x17F,
    };
}
