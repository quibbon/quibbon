using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quibbon.Platform;

/// <summary>
/// Asks Windows what only its own PowerShell can tell. Every script is fixed text of Quibbon. What differs goes in as an environment
/// variable, so that a name can never become a command.
/// </summary>
public sealed class WindowsShell(IProcessRunner runner)
{
    // The one that every Windows has. It has to be found without the path, which somebody may have changed.
    private static readonly string Program = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <param name="script">It ends with one object, whose lists are in <c>@( )</c>.</param>
    /// <exception cref="ProcessFailedException">It did not work.</exception>
    public async Task<JsonNode> AskAsync(string script, TimeSpan timeout, CancellationToken cancellation, IReadOnlyDictionary<string, string>? values = null)
    {
        var whole = $$"""
            $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
            try { ConvertTo-Json -Compress -Depth 6 -InputObject (& { {{script}} }) } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }
            """;
        var result = await runner.RunAsync(Program, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(whole))], timeout, cancellation, environment: values);
        if (result.ExitCode != 0) throw new ProcessFailedException($"Windows did not answer: {Text.OneLine(result.Error.Length > 0 ? result.Error : result.Output, 300)}");
        try
        {
            return JsonNode.Parse(result.Output) ?? throw new ProcessFailedException("Windows gave an empty answer.");
        }
        catch (JsonException)
        {
            throw new ProcessFailedException($"Windows gave an answer that cannot be read: {Text.OneLine(result.Output, 200)}");
        }
    }

    /// <summary>A list in an answer. One that is missing is empty.</summary>
    public static IEnumerable<JsonNode> ListOf(JsonNode? answer, string name) => (answer?[name] as JsonArray ?? []).OfType<JsonNode>();

    public static string TextOf(JsonNode? item, string name) => item?[name]?.ToString() ?? "";

    public static long NumberOf(JsonNode? item, string name) => long.TryParse(TextOf(item, name), System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;
}
