using System.Net;
using System.Text.RegularExpressions;
using Quibbon.Llm;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <param name="LastFour">All that anybody sees of a key again.</param>
/// <param name="Problem">Why Anthropic did not accept it the last time. Empty: it works. Null: nobody tried since the hub started.</param>
public sealed record AiKeyInfo(string LastFour, DateTimeOffset AddedAt, string? Problem);

/// <summary>
/// The keys of clients for the API of Anthropic. A key only goes in: it leaves here in requests to Anthropic for the servers of its client, and nowhere
/// else. The file belongs to the service alone.
/// </summary>
/// <param name="http">Must not follow redirects, because it would take the key along.</param>
public sealed partial class AiKeys(string path, string model, int timeoutSeconds, HttpClient http, TimeProvider clock) : IDisposable
{
    private const string NotAKey = "That is not an API key of Anthropic. It begins with sk-ant-api, and you make it in the Claude Console.";

    // No record, because that one writes all it has into logs.
    private sealed class Kept
    {
        public string Key { get; init; } = "";
        public DateTimeOffset AddedAt { get; init; }
    }

    private sealed class Entry(Kept kept, ILanguageModel model)
    {
        public Kept Kept => kept;
        public ILanguageModel Model => model;
        public string? Problem { get; set; }
    }

    private readonly Lock _lock = new();
    private Dictionary<string, Entry>? _entries;

    public static string FileIn(string data) => Path.Combine(data, "client-ai-keys.json");

    /// <summary>For requests that carry a key.</summary>
    public static HttpClient CreateClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The file could not be read and was put aside, so the servers of these clients use the AI of the hub.</summary>
    public bool IsLost { get; private set; }

    /// <summary>What the pages say about the model.</summary>
    public string Description => $"claude · {model}, with the key of the client";

    private Dictionary<string, Entry> Entries
    {
        get
        {
            if (_entries is not null) return _entries;
            var wasThere = File.Exists(path);
            var kept = OwnFile.Read<Dictionary<string, Kept>>(path) ?? [];
            IsLost = wasThere && !File.Exists(path);
            return _entries = kept.ToDictionary(k => k.Key, k => new Entry(k.Value, ModelWith(k.Value.Key)));
        }
    }

    /// <summary>The address is part of <see cref="ClaudeModel"/>, and nobody can set another one.</summary>
    private ClaudeModel ModelWith(string key) => new(http, new LlmSettings { Model = model, ApiKey = key, TimeoutSeconds = timeoutSeconds });

    /// <returns>Null when the client has none.</returns>
    public AiKeyInfo? Of(string client)
    {
        lock (_lock) return Entries.GetValueOrDefault(client) is { } e ? new AiKeyInfo(e.Kept.Key[^4..], e.Kept.AddedAt, e.Problem) : null;
    }

    /// <returns>Null when the client has none, so its servers use the AI of the hub.</returns>
    public ILanguageModel? ModelOf(string client)
    {
        lock (_lock) return Entries.GetValueOrDefault(client) is { } entry ? new OwnModel(this, entry) : null;
    }

    /// <summary>Tries a key with one small question, and keeps it when that works.</summary>
    /// <param name="mayKeep">Asked after the question, because the client may be gone by then, or the person.</param>
    /// <exception cref="RejectedException">It is no key, or does not work. The one from before stays.</exception>
    public async Task<AiKeyInfo> SetAsync(string client, string key, Func<bool> mayKeep, CancellationToken cancellation)
    {
        key = key.Trim();
        if (!Form().IsMatch(key)) throw new RejectedException(NotAKey);
        var its = ModelWith(key);
        try
        {
            await its.TryAsync(cancellation);
        }
        catch (LlmException e)
        {
            throw new RejectedException($"The key was not kept, because a small test with it failed. {Reason(e, key)}");
        }

        lock (_lock)
        {
            if (!mayKeep()) throw new RejectedException("The key was not kept, because something changed in the meantime. Try again.");
            var before = Entries.GetValueOrDefault(client);
            Entries[client] = new Entry(new Kept { Key = key, AddedAt = clock.GetUtcNow() }, its) { Problem = "" };
            try
            {
                Save();
            }
            catch
            {
                if (before is null) Entries.Remove(client);
                else Entries[client] = before;
                throw;
            }
        }

        return Of(client)!;
    }

    /// <returns>False when there was none.</returns>
    public bool Remove(string client)
    {
        lock (_lock)
        {
            if (!Entries.Remove(client, out var entry)) return false;
            try
            {
                Save();
            }
            catch
            {
                Entries[client] = entry;
                throw;
            }

            return true;
        }
    }

    private void Save() => OwnFile.Write(path, Entries.ToDictionary(e => e.Key, e => e.Value.Kept), toDisk: true, onlyOwner: true);

    /// <summary>For everybody who sees the problem, so nothing about the network of the hub, and never the key, whatever the other side answers.</summary>
    private static string Reason(LlmException e, string key) => e.IsConnection ? "Anthropic cannot be reached." : e.Message.Replace(key, "(the key)", StringComparison.OrdinalIgnoreCase);

    private sealed class OwnModel(AiKeys keys, Entry entry) : ILanguageModel
    {
        public async Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
        {
            try
            {
                var answer = await entry.Model.AnswerAsync(request, cancellation);
                Note("");
                return answer;
            }
            catch (LlmException e)
            {
                var reason = Reason(e, entry.Kept.Key);
                // Too many questions at a time, or a server in trouble, say nothing about the key.
                if (e.Status is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)) Note(reason);
                throw new NoAiException($"The client's own AI key did not work, and the AI of the hub is not used instead. {reason}");
            }
        }

        private void Note(string problem)
        {
            lock (keys._lock) entry.Problem = problem;
        }
    }

    public void Dispose() => http.Dispose();

    /// <summary>Not a token of Claude Code (sk-ant-oat) or of an administrator there.</summary>
    [GeneratedRegex("^sk-ant-api[A-Za-z0-9_-]{16,300}$", RegexOptions.CultureInvariant)]
    private static partial Regex Form();
}
