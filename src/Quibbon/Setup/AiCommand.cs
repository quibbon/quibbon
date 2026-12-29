using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Quibbon.Setup;

/// <param name="ProgramFolders">Where the service finds programs. It cannot look into the home folders.</param>
/// <param name="AsService">Runs a program with the account of the service in this terminal, and gives it the text as its input if there is one. The result is its exit code.</param>
/// <param name="HasHub">Whether this server has joined a hub.</param>
public sealed record AiTools(IReadOnlyList<string> ProgramFolders, HttpClient Http, Func<IReadOnlyList<string>, string?, int> AsService, bool HasHub)
{
    private const string Account = "quibbon";

    public static AiTools OfThisServer(HttpClient http, bool hasHub) => new(["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin"], http, RunAsService, hasHub);

    private static int RunAsService(IReadOnlyList<string> command, string? input)
    {
        // The sign-in has to be in the home folder of the service, with the service as its owner.
        var start = new ProcessStartInfo("runuser") { WorkingDirectory = DefaultPaths.Data, UseShellExecute = false, RedirectStandardInput = input is not null };
        foreach (var part in (string[])["-u", Account, "--", "env", $"HOME={DefaultPaths.Data}", .. command]) start.ArgumentList.Add(part);
        try
        {
            using var process = Process.Start(start)!;
            if (input is not null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }

            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}

/// <summary>
/// <c>quibbon set-ai</c>: lets the administrator choose the AI that looks for the cause of problems, asks only what that one needs, and writes it into
/// the settings. The command then lets the service ask it something, and takes everything back when there is no answer.
/// </summary>
public static partial class AiCommand
{
    private const string ClaudeToken = "CLAUDE_CODE_OAUTH_TOKEN", ApiKey = "QUIBBON_LLM__APIKEY", Section = "llm", Unchanged = ConnectCommand.Unchanged;
    private const string Ollama = ServerScan.OllamaUrl + "/v1";

    /// <summary>A smaller context leaves no room for logs.</summary>
    private const int GoodContext = 16000, LocalTimeout = 900;

    /// <param name="Set">What changes in the section llm, as JSON.</param>
    /// <param name="Variables">What changes in the environment file. Null removes a line.</param>
    private sealed record Choice(string Done, Dictionary<string, string> Set, params (string Name, string? Value)[] Variables);

    public static async Task<int> RunAsync(string settingsPath, Terminal terminal, AiTools tools, bool onlyClaude, CancellationToken cancellation)
    {
        if (ConnectCommand.Read(settingsPath) is not { } settings) return ConnectCommand.Problem($"There are no settings that can be read at {settingsPath}.");
        var before = SettingsText.Get(settings, Section, "provider");
        try
        {
            var choice = onlyClaude ? Claude(settings, terminal, tools) : await AskAsync(settings, terminal, tools, cancellation);
            var isOther = JsonSerializer.Deserialize<string>(choice.Set["provider"]) != before;
            // It belongs to the model from before.
            if (isOther && !choice.Set.ContainsKey("contextTokens")) choice.Set["contextTokens"] = "0";
            // What is empty anyway needs no line.
            foreach (var (name, value) in choice.Set.Where(s => s.Value is not ("0" or "\"\"") || SettingsText.Get(settings, Section, s.Key) is not null)) settings = SettingsText.Set(settings, Section, name, value);
            ConnectCommand.Save(settingsPath, settings, choice.Variables);
            terminal.Out.WriteLine($"Saved. {choice.Done}");
            return 0;
        }
        catch (RejectedException e)
        {
            return ConnectCommand.Problem($"{e.Message} {Unchanged}");
        }
    }

    private static async Task<Choice> AskAsync(string settings, Terminal terminal, AiTools tools, CancellationToken cancellation)
    {
        var local = await OllamaModelsAsync(tools.Http, ServerScan.OllamaUrl, cancellation);
        List<(string Text, Func<Task<Choice>> Choose)> choices =
        [
            ("Claude, with your subscription or an API key", () => Task.FromResult(Claude(settings, terminal, tools))),
            ("Codex, with your ChatGPT account or an API key of OpenAI", () => Task.FromResult(Codex(settings, terminal, tools))),
            ($"A local model of the Ollama on this server, {(local is null ? "which was not found" : $"which has {local.Count}")}. No log leaves the server.",
                () => local is { Count: > 0 } ? OpenAiAsync(Ollama, "", local, terminal, tools, cancellation) : throw new RejectedException(local is null
                    ? "There is no Ollama on this server. Install it from https://ollama.com, get a model with \"ollama pull NAME\", then run this again."
                    : "This Ollama has no model yet. Get one with \"ollama pull NAME\", then run this again.")),
            ("Any other address with the interface of OpenAI, such as Ollama, LM Studio or llama.cpp on another computer", () => OtherAsync(terminal, tools, cancellation)),
        ];
        if (tools.HasHub) choices.Add(("The AI of the hub", () => Task.FromResult(new Choice("This server uses the AI of its hub.", Provider("hub")))));
        choices.Add(("None. Monitoring and alerts work without one.", () => Task.FromResult(new Choice("Quibbon reports problems and does not look for the cause.", Provider("none")))));

        terminal.Out.WriteLine("Which AI should look for the cause when something breaks? One that is not on this server gets parts of your logs.");
        return await choices[Pick(terminal, [.. choices.Select(c => c.Text)])].Choose();
    }

    private static Dictionary<string, string> Provider(string name) => new() { ["provider"] = JsonSerializer.Serialize(name) };

    private static int Pick(Terminal terminal, IReadOnlyList<string> texts)
    {
        for (var i = 0; i < texts.Count; i++) terminal.Out.WriteLine($"  {i + 1}. {texts[i]}");
        while (true)
        {
            var answer = terminal.Ask("Number, or Enter to stop: ")?.Trim() ?? "";
            if (answer.Length == 0) throw new RejectedException("Stopped.");
            if (int.TryParse(answer, out var number) && number >= 1 && number <= texts.Count) return number - 1;
        }
    }

    private static Choice Claude(string settings, Terminal terminal, AiTools tools)
    {
        terminal.Out.WriteLine("""
            Claude gets parts of your logs when Quibbon looks for a cause. There are two ways:
              - With your subscription: install Claude Code on this server, run "claude setup-token" on any computer, and paste the token here.
              - With an API key of the Claude Console, which is paid by use. For a team, this is the better one, because a token belongs to one person.
            """);
        var secret = ConnectCommand.Clean(terminal.Hidden("The token or the API key (not shown): "), ClaudeToken, ApiKey, "ANTHROPIC_API_KEY");
        var isToken = secret.StartsWith("sk-ant-oat", StringComparison.Ordinal);
        if (!isToken && !secret.StartsWith("sk-ant-api", StringComparison.Ordinal) || !Secret().IsMatch(secret))
            throw new RejectedException("That is neither a token of Claude Code, which begins with sk-ant-oat, nor an API key, which begins with sk-ant-api.");

        var provider = isToken ? "claude-cli" : "claude";
        if (isToken) _ = Program(settings, "claude", "Claude Code", tools);
        var usual = ModelOf(settings, provider) is { Length: > 0 } now ? now : isToken ? "haiku" : LlmSettings.UsualClaude;
        var model = AskModel(terminal, $"Which model{(isToken ? ", such as haiku, sonnet or opus" : "")} [{usual}]: ", usual);
        return new Choice($"Quibbon uses {model}, {(isToken ? "through Claude Code" : "through the Claude API")}.", new(Provider(provider)) { ["model"] = JsonSerializer.Serialize(model) }, (isToken ? ClaudeToken : ApiKey, secret));
    }

    private static Choice Codex(string settings, Terminal terminal, AiTools tools)
    {
        const string Name = "codex-cli";
        var program = Program(settings, "codex", "Codex", tools);
        terminal.Out.WriteLine("OpenAI gets parts of your logs when Quibbon looks for a cause. The sign-in is for the account of Quibbon on this server, and not for yours.");
        var isIn = tools.AsService([program, "login", "status"], null) == 0;
        if (!isIn || terminal.Ask("Codex is signed in already. Keep that? [Y/n]: ")?.Trim().ToLowerInvariant() is "n" or "no")
        {
            var way = Pick(terminal, ["With your ChatGPT account. You get a code and enter it in the browser of any computer. Switch on sign-in with a device code in the security settings of ChatGPT first.",
                "With an API key of OpenAI, which is paid by use. For a team, this is the better one."]);
            string? key = null;
            if (way == 1)
            {
                key = ConnectCommand.Clean(terminal.Hidden("The API key (not shown): "), "OPENAI_API_KEY", "CODEX_API_KEY");
                if (!key.StartsWith("sk-", StringComparison.Ordinal) || !Secret().IsMatch(key)) throw new RejectedException("That is not an API key of OpenAI, which begins with sk-.");
            }

            if (tools.AsService([program, "login", key is null ? "--device-auth" : "--with-api-key"], key) != 0) throw new RejectedException("Codex could not sign in.");
        }

        var usual = ModelOf(settings, Name) ?? "";
        var model = AskModel(terminal, $"Which model [{(usual.Length > 0 ? usual : "what Codex chooses")}]: ", usual);
        return new Choice($"Quibbon uses {(model.Length > 0 ? model : "the usual model")}, through Codex.", new(Provider(Name)) { ["model"] = JsonSerializer.Serialize(model) });
    }

    private static async Task<Choice> OtherAsync(Terminal terminal, AiTools tools, CancellationToken cancellation)
    {
        var text = terminal.Ask("The address, such as http://192.168.1.20:11434/v1: ")?.Trim() ?? "";
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0) throw new RejectedException("That is not an address that begins with http:// or https://.");
        var url = uri.AbsolutePath == "/" ? $"{uri.GetLeftPart(UriPartial.Authority)}/v1" : uri.AbsoluteUri.TrimEnd('/');
        if (uri.Scheme == "http" && !uri.IsLoopback) terminal.Out.WriteLine("With http, everybody on the way to this computer can read the logs and the key. Use it in your own network only.");
        var key = ConnectCommand.Clean(terminal.Hidden("Its API key (not shown), or Enter if it needs none: "), ApiKey);
        if (key.Length > 0 && !AnyKey().IsMatch(key)) throw new RejectedException("That is not an API key.");
        return await OpenAiAsync(url, key, await ModelsAsync(tools.Http, url, key, cancellation), terminal, tools, cancellation);
    }

    private static async Task<Choice> OpenAiAsync(string url, string key, IReadOnlyList<string> models, Terminal terminal, AiTools tools, CancellationToken cancellation)
    {
        // Some companies offer hundreds.
        const int Most = 30;
        string model;
        if (models.Count is > 0 and <= Most)
        {
            terminal.Out.WriteLine("Which model? README.md, \"Which local model is good enough\", shows how well some of them do.");
            model = models[Pick(terminal, models)];
        }
        else
        {
            model = AskModel(terminal, "Which model: ", "");
            if (model.Length == 0) throw new RejectedException("There is no model without a name.");
        }

        var set = new Dictionary<string, string>(Provider("openai"))
        {
            ["baseUrl"] = JsonSerializer.Serialize(url, Plain), ["model"] = JsonSerializer.Serialize(model, Plain), ["timeoutSeconds"] = $"{LocalTimeout}", ["contextTokens"] = "0",
            // A key that is still there from another AI must not go to this address.
            ["apiKey"] = "\"\"",
        };
        var root = url.EndsWith("/v1", StringComparison.Ordinal) ? url[..^3] : null;
        if (root is not null && key.Length == 0 && await OllamaModelsAsync(tools.Http, root, cancellation) is not null)
        {
            terminal.Out.WriteLine($"Starting {model}, to see how much it can read. This can take a minute.");
            if (await OllamaContextAsync(tools.Http, root, model, cancellation) is { } context)
            {
                if (context >= 4000) set["contextTokens"] = $"{context}";
                if (context < GoodContext) terminal.Out.WriteLine($"""
                    This Ollama reads only {context} tokens at once, so most of the logs are left out. To change that where Ollama runs, on Linux with "sudo systemctl edit ollama":
                      [Service]
                      Environment=OLLAMA_CONTEXT_LENGTH=16384
                    Then run "sudo systemctl restart ollama", and set-ai once more. It needs more memory.
                    """);
            }
        }

        return new Choice($"Quibbon uses {model} at {url}.", set, (ApiKey, key.Length > 0 ? key : null));
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string? ModelOf(string settings, string provider) => SettingsText.Get(settings, Section, "provider") == provider ? SettingsText.Get(settings, Section, "model") : null;

    private static string AskModel(Terminal terminal, string question, string usual)
    {
        var model = terminal.Ask(question)?.Trim() ?? "";
        if (model.Length == 0) return usual;
        return Model().IsMatch(model) ? model : throw new RejectedException("That is not the name of a model.");
    }

    private static string Program(string settings, string name, string title, AiTools tools) =>
        SettingsText.Get(settings, Section, "cliPath") is { Length: > 0 } path && Path.GetFileNameWithoutExtension(path) == name ? path
        : tools.ProgramFolders.Select(f => Path.Combine(f, name)).FirstOrDefault(File.Exists)
        ?? throw new RejectedException($"This needs {title} on this server, in a folder for all accounts such as /usr/bin. Install it, then run this again.");

    private static async Task<IReadOnlyList<string>> ModelsAsync(HttpClient http, string url, string key, CancellationToken cancellation)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}/models");
            if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var limit = Limit(TimeSpan.FromSeconds(10), cancellation);
            using var response = await http.SendAsync(request, limit.Token);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) throw new RejectedException(key.Length > 0 ? "This address refuses the key." : "This address needs a key.");
            // Not every server has a list.
            return response.IsSuccessStatusCode ? Names(JsonNode.Parse(await response.Content.ReadAsStringAsync(limit.Token)), "data", "id") : [];
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return [];
        }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            throw new RejectedException($"{url} does not answer this server: {(e is HttpRequestException ? e.Message.TrimEnd('.') : "it takes too long")}.");
        }
    }

    /// <returns>Null: there is no Ollama.</returns>
    internal static async Task<IReadOnlyList<string>?> OllamaModelsAsync(HttpClient http, string root, CancellationToken cancellation) =>
        await JsonAsync(http, new HttpRequestMessage(HttpMethod.Get, $"{root}/api/tags"), TimeSpan.FromSeconds(3), cancellation) is JsonObject answer && answer.ContainsKey("models") ? Names(answer, "models", "name") : null;

    /// <summary>What the model really gets here, which is less than what it could read.</summary>
    private static async Task<int?> OllamaContextAsync(HttpClient http, string root, string model, CancellationToken cancellation)
    {
        // Without a question, this only loads it.
        var load = new HttpRequestMessage(HttpMethod.Post, $"{root}/api/generate") { Content = new StringContent(new JsonObject { ["model"] = model }.ToJsonString(), Encoding.UTF8, "application/json") };
        if (await JsonAsync(http, load, TimeSpan.FromMinutes(5), cancellation) is null) return null;
        var running = await JsonAsync(http, new HttpRequestMessage(HttpMethod.Get, $"{root}/api/ps"), TimeSpan.FromSeconds(10), cancellation);
        return (running?["models"] as JsonArray)?.FirstOrDefault(m => (string?)m?["name"] == model)?["context_length"] is JsonValue value && value.TryGetValue<int>(out var length) ? length : null;
    }

    private static async Task<JsonNode?> JsonAsync(HttpClient http, HttpRequestMessage request, TimeSpan patience, CancellationToken cancellation)
    {
        using var _ = request;
        using var limit = Limit(patience, cancellation);
        try
        {
            using var response = await http.SendAsync(request, limit.Token);
            return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync(limit.Token)) : null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    private static CancellationTokenSource Limit(TimeSpan patience, CancellationToken cancellation)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(patience);
        return limit;
    }

    private static List<string> Names(JsonNode? answer, string list, string name) =>
        [.. (answer?[list] as JsonArray ?? []).Select(m => m?[name]?.ToString()).OfType<string>().Where(n => Model().IsMatch(n)).Order(StringComparer.Ordinal)];

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{30,500}\z")]
    private static partial Regex Secret();

    [GeneratedRegex(@"\A[!-~]{1,1000}\z")]
    private static partial Regex AnyKey();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:/@\[\]-]{0,199}\z")]
    private static partial Regex Model();
}
