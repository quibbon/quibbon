using System.Text.Json;
using System.Text.Json.Nodes;
using Quibbon.Platform;

namespace Quibbon.Llm;

/// <summary>
/// Runs an AI command line program that the operator installed and signed in to, once per answer, in an empty directory and with
/// its own tools turned off. Quibbon never sees or stores that sign-in.
/// </summary>
public abstract class CliModel(IProcessRunner runner, LlmSettings settings, string program) : ILanguageModel
{
    protected LlmSettings Settings => settings;

    public int ContextTokens => settings.ContextTokens;

    public async Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
    {
        var directory = Directory.CreateTempSubdirectory("quibbon-llm-");
        try
        {
            return await RunAsync(request, directory.FullName, cancellation);
        }
        catch (Exception e) when (e is ProcessFailedException or JsonException or IOException)
        {
            throw new LlmException($"{program} failed: {e.Message}");
        }
        finally
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (IOException)
            {
                // Still held by a process that is ending; it is an empty directory in the temp folder.
            }
        }
    }

    protected abstract Task<LlmAnswer> RunAsync(LlmRequest request, string directory, CancellationToken cancellation);

    protected Task<ProcessResult> StartAsync(IReadOnlyList<string> arguments, string input, string directory, CancellationToken cancellation) =>
        runner.RunAsync(settings.CliPath.Length > 0 ? settings.CliPath : program, arguments, TimeSpan.FromSeconds(settings.TimeoutSeconds), cancellation, input, directory);
}

/// <summary>Claude Code in print mode, without tools, MCP servers, plugins or the operator's own settings.</summary>
public sealed class ClaudeCliModel(IProcessRunner runner, LlmSettings settings) : CliModel(runner, settings, "claude")
{
    protected override async Task<LlmAnswer> RunAsync(LlmRequest request, string directory, CancellationToken cancellation)
    {
        List<string> arguments =
        [
            "--print", "--output-format", "json", "--json-schema", request.Schema.ToJsonString(), "--system-prompt", request.System,
            "--tools", "", "--restricted", "--safe-mode", "--strict-mcp-config", "--no-session-persistence",
        ];
        if (Settings.Model.Length > 0) arguments.AddRange(["--model", Settings.Model]);

        var result = await StartAsync(arguments, request.Prompt, directory, cancellation);
        if (!result.Output.StartsWith('{')) throw new LlmException($"claude ended with exit code {result.ExitCode}: {Text.OneLine(result.Combined, 300)}");
        var json = JsonNode.Parse(result.Output)!;
        if (json["is_error"]?.GetValue<bool>() == true) throw new LlmException($"claude reported an error: {Text.OneLine(json["result"]?.ToString() ?? "no details", 300)}");
        var text = json["structured_output"]?.ToJsonString() ?? json["result"]?.ToString() ?? throw new LlmException("claude gave an empty answer.");
        return new LlmAnswer(text, HttpModel.UseOf(json["usage"]));
    }
}

/// <summary>Codex in exec mode: its shell tool off, its sandbox read-only, and the operator's own settings ignored.</summary>
public sealed class CodexCliModel(IProcessRunner runner, LlmSettings settings) : CliModel(runner, settings, "codex")
{
    protected override async Task<LlmAnswer> RunAsync(LlmRequest request, string directory, CancellationToken cancellation)
    {
        var schema = Path.Combine(directory, "schema.json");
        var answer = Path.Combine(directory, "answer.json");
        await File.WriteAllTextAsync(schema, request.Schema.ToJsonString(), cancellation);

        List<string> arguments =
        [
            "exec", "--sandbox", "read-only", "--disable", "shell_tool", "--ephemeral", "--ignore-user-config", "--ignore-rules",
            "--skip-git-repo-check", "--output-schema", schema, "--output-last-message", answer,
        ];
        if (Settings.Model.Length > 0) arguments.AddRange(["--model", Settings.Model]);
        arguments.Add("-");

        var result = await StartAsync(arguments, request.System + "\n\n" + request.Prompt, directory, cancellation);
        // It writes about every attempt, and the reason comes last.
        if (result.ExitCode != 0) throw new LlmException($"codex ended with exit code {result.ExitCode}: {Text.OneLine(result.Error.TrimEnd().Split('\n')[^1], 300)}");
        return File.Exists(answer) ? new LlmAnswer(await File.ReadAllTextAsync(answer, cancellation)) : throw new LlmException("codex gave no answer.");
    }
}

/// <summary>For running without an LLM: monitoring and alerts still work.</summary>
public sealed class NoModel : ILanguageModel
{
    public Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation) => throw new LlmException("No LLM is configured.");
}
