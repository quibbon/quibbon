using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Guardkeep.Llm;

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

        if (status != HttpStatusCode.OK) throw new LlmException($"The model server answered with status {(int)status}: {HttpModel.ErrorOf(json)}");
        return json?["choices"]?[0]?["message"]?["content"]?.ToString() is { Length: > 0 } content ? new LlmAnswer(content, HttpModel.UseOf(json["usage"])) : throw new LlmException("The model gave an empty answer.");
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

/// <summary>Claude through the Anthropic Messages API, with an API key.</summary>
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
            ["system"] = request.System,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = request.Prompt }),
            ["output_config"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = request.Schema.DeepClone() } },
        };
        var message = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        message.Headers.Add("x-api-key", settings.ApiKey);
        message.Headers.Add("anthropic-version", "2026-10-21");

        var (status, json) = await HttpModel.SendAsync(http, message, body, settings.TimeoutSeconds, cancellation);
        if (status != HttpStatusCode.OK) throw new LlmException($"The Claude API answered with status {(int)status}: {HttpModel.ErrorOf(json)}");
        if (json?["stop_reason"]?.ToString() is not "end_turn" and var reason) throw new LlmException($"Claude stopped without a complete answer ({reason}).");
        var text = string.Concat((json["content"] as JsonArray ?? []).Where(b => b?["type"]?.ToString() == "text").Select(b => b!["text"]!.ToString()));
        return text.Length > 0 ? new LlmAnswer(text, HttpModel.UseOf(json["usage"])) : throw new LlmException("Claude gave an empty answer.");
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
            throw new LlmException($"The model server cannot be reached: {e.Message}");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new LlmException($"The model did not answer within {timeoutSeconds} seconds.");
        }
    }

    /// <summary>OpenAI and Anthropic use different names, and Anthropic counts what came from its cache apart.</summary>
    public static TokenUse? UseOf(JsonNode? usage)
    {
        long Sum(params string[] names) => names.Sum(n => usage is JsonObject o && o[n] is JsonValue v && v.TryGetValue(out long tokens) ? Math.Clamp(tokens, 0, int.MaxValue) : 0);
        var use = new TokenUse(Sum("prompt_tokens", "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens"), Sum("completion_tokens", "output_tokens"));
        return use.Input > 0 ? use : null;
    }

    public static string ErrorOf(JsonNode? json)
    {
        var error = json is JsonObject o ? o["error"] : json;
        return Text.OneLine((error is JsonObject e ? e["message"] : error)?.ToString() ?? "no details", 300);
    }
}
