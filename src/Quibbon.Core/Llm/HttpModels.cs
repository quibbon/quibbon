using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quibbon.Llm;

/// <summary>Any server with an OpenAI-compatible chat endpoint: OpenAI, Ollama, llama.cpp, LM Studio, vLLM, DeepSeek, a company gateway.</summary>
public sealed class OpenAiCompatibleModel(HttpClient http, LlmSettings settings) : ILanguageModel
{
    private bool _schemaSupported = true;

    public int ContextTokens => settings.ContextTokens;

    public async Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
    {
        var (status, json) = await SendAsync(request, _schemaSupported, cancellation);
        if (_schemaSupported && status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            // Some servers do not know response_format. The prompt describes the format too, so the answer is still usable.
            var retry = await SendAsync(request, false, cancellation);
            if (retry.Status == HttpStatusCode.OK)
            {
                _schemaSupported = false;
                (status, json) = retry;
            }
        }

        if (status != HttpStatusCode.OK) throw new LlmException($"The model server answered with status {(int)status}: {HttpModel.ErrorOf(json)}") { Status = status, IsFree = HttpModel.IsRefusal(status) };
        return json?["choices"]?[0]?["message"]?["content"]?.ToString() is { Length: > 0 } content ? new LlmAnswer(content, HttpModel.UseOf(json["usage"])) : throw new LlmException("The model gave an empty answer.") { Use = HttpModel.UseOf(json?["usage"]) };
    }

    private Task<(HttpStatusCode Status, JsonNode? Json)> SendAsync(LlmRequest request, bool withSchema, CancellationToken cancellation)
    {
        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.System },
                new JsonObject { ["role"] = "user", ["content"] = request.Prompt }),
        };
        if (withSchema)
            body["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "next_step", ["strict"] = true, ["schema"] = request.Schema.DeepClone() },
            };

        var message = new HttpRequestMessage(HttpMethod.Post, settings.BaseUrl.TrimEnd('/') + "/chat/completions");
        if (settings.ApiKey.Length > 0) message.Headers.Add("Authorization", $"Bearer {settings.ApiKey}");
        return HttpModel.SendAsync(http, message, body, settings.TimeoutSeconds, cancellation);
    }
}

/// <summary>
/// Claude through the Anthropic Messages API, with an API key. Each step of an investigation sends all earlier ones again, so these are marked for the
/// cache of Anthropic, where they stay for five minutes. A question about something else never has the same beginning, because each incident has its own
/// markers, and what comes before is kept apart by <see cref="LlmRequest.Owner"/>.
/// </summary>
public sealed class ClaudeModel(HttpClient http, LlmSettings settings) : ILanguageModel
{
    // Thinking counts towards this limit, so it is far above the size of an answer.
    private const int MaxTokens = 16000;

    public int ContextTokens => settings.ContextTokens;

    public async Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
    {
        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["max_tokens"] = MaxTokens,
            ["system"] = System(request),
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = Content(request) }),
            ["output_config"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = request.Schema.DeepClone() } },
        };
        var json = await SendAsync(body, cancellation);
        if (json?["stop_reason"]?.ToString() is not "end_turn" and var reason) throw new LlmException($"Claude stopped without a complete answer ({reason}).") { Use = HttpModel.UseOf(json?["usage"]) };
        var text = string.Concat((json["content"] as JsonArray ?? []).Where(b => b?["type"]?.ToString() == "text").Select(b => b!["text"]!.ToString()));
        return text.Length > 0 ? new LlmAnswer(text, HttpModel.UseOf(json["usage"])) : throw new LlmException("Claude gave an empty answer.") { Use = HttpModel.UseOf(json["usage"]) };
    }

    private static JsonArray System(LlmRequest request)
    {
        // Only the same beginning is found again, so an owner at the very beginning keeps each one apart.
        var blocks = new JsonArray();
        if (request.Owner.Length > 0) blocks.Add(Block($"Reference: {request.Owner}"));
        blocks.Add(Block(request.System, isCached: !request.IsLast));
        return blocks;
    }

    /// <summary>
    /// One block for each entry, because Anthropic only finds the end of a block again. The mark is on the last entry, and not on the line after it,
    /// which the next step does not have in this place.
    /// </summary>
    private static JsonArray Content(LlmRequest request)
    {
        var parts = Prompt.Parts(request.Prompt);
        // The last answer has another schema, which makes Anthropic forget what it kept. Writing it down once more would only cost.
        return new JsonArray([.. parts.Select((p, i) => Block(p, isCached: !request.IsLast && i == parts.Count - 2))]);
    }

    private static JsonObject Block(string text, bool isCached = false)
    {
        var block = new JsonObject { ["type"] = "text", ["text"] = text };
        if (isCached) block["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        return block;
    }

    /// <summary>One very small question, to see whether the key and the model work.</summary>
    /// <exception cref="LlmException">They do not.</exception>
    public Task TryAsync(CancellationToken cancellation) => SendAsync(new JsonObject
    {
        ["model"] = settings.Model, ["max_tokens"] = 16, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Say OK." }),
    }, cancellation);

    private async Task<JsonNode?> SendAsync(JsonObject body, CancellationToken cancellation)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        message.Headers.Add("x-api-key", settings.ApiKey);
        message.Headers.Add("anthropic-version", "2026-10-21");

        var (status, json) = await HttpModel.SendAsync(http, message, body, settings.TimeoutSeconds, cancellation);
        return status == HttpStatusCode.OK ? json : throw new LlmException($"The Claude API answered with status {(int)status}: {HttpModel.ErrorOf(json)}") { Status = status, IsFree = HttpModel.IsRefusal(status) };
    }
}

internal static class HttpModel
{
    public static async Task<(HttpStatusCode Status, JsonNode? Json)> SendAsync(HttpClient http, HttpRequestMessage message, JsonObject body, int timeoutSeconds, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using (message)
            {
                message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(message, limit.Token);
                var text = await response.Content.ReadAsStringAsync(limit.Token);
                JsonNode? json;
                try
                {
                    json = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    json = JsonValue.Create(text);
                }

                return (response.StatusCode, json);
            }
        }
        catch (HttpRequestException e)
        {
            throw new LlmException($"The model server cannot be reached: {e.Message}")
            {
                IsConnection = true,
                IsFree = e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError,
            };
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new LlmException($"The model did not answer within {timeoutSeconds} seconds.");
        }
    }

    /// <summary>The server did not accept the question at all. After any other error, the model may have worked.</summary>
    public static bool IsRefusal(HttpStatusCode status) => (int)status is >= 400 and < 500;

    /// <summary>OpenAI and Anthropic use different names, and Anthropic counts what came from its cache apart.</summary>
    public static TokenUse? UseOf(JsonNode? usage)
    {
        static long Of(JsonNode? from, string name) => from is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out long tokens) ? Math.Clamp(tokens, 0, int.MaxValue) : 0;
        var (read, written) = (Of(usage, "cache_read_input_tokens"), Of(usage, "cache_creation_input_tokens"));
        var forAnHour = Math.Min(written, Of((usage as JsonObject)?["cache_creation"], "ephemeral_1h_input_tokens"));
        var use = new TokenUse(Of(usage, "prompt_tokens") + Of(usage, "input_tokens") + read + written, Of(usage, "completion_tokens") + Of(usage, "output_tokens"))
        {
            CacheRead = read, CacheWritten = written - forAnHour, CacheWrittenLong = forAnHour,
        };
        return use.Input > 0 ? use : null;
    }

    public static string ErrorOf(JsonNode? json)
    {
        var error = json is JsonObject o ? o["error"] : json;
        return Text.OneLine((error is JsonObject e ? e["message"] : error)?.ToString() ?? "no details", 300);
    }
}
