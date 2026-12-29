using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Quibbon.Llm;

/// <param name="Schema">The JSON schema of the answer.</param>
public sealed record LlmRequest(string System, string Prompt, JsonObject Schema)
{
    /// <summary>The investigation ends with the answer, so nobody asks again with the same beginning.</summary>
    public bool IsLast { get; init; }

    /// <summary>Whose servers this is about. A model server never uses the cache of one owner for another. A server cannot name its owner itself, so it does not travel.</summary>
    [JsonIgnore]
    public string Owner { get; init; } = "";
}

/// <param name="Input">All that the model read, including what it took from a cache.</param>
/// <param name="Output">All that it wrote, including its thinking.</param>
public sealed record TokenUse(long Input, long Output)
{
    /// <summary>The part of <see cref="Input"/> that came from a cache, which costs less.</summary>
    public long CacheRead { get; init; }

    /// <summary>The part of <see cref="Input"/> that was written into a cache for five minutes, which costs more.</summary>
    public long CacheWritten { get; init; }

    /// <summary>The same, for an hour.</summary>
    public long CacheWrittenLong { get; init; }
}

/// <param name="Use">What the model server says. Null: it does not say.</param>
public sealed record LlmAnswer(string Text, TokenUse? Use = null);

/// <summary>The model could not be reached or gave no usable answer.</summary>
public class LlmException(string message) : Exception(message)
{
    /// <summary>What it used all the same, if the model server said so.</summary>
    public TokenUse? Use { get; init; }

    /// <summary>The model server cannot be reached. The message can name addresses in the network of this server.</summary>
    public bool IsConnection { get; init; }

    /// <summary>With which status the model server refused, if it did.</summary>
    public HttpStatusCode? Status { get; init; }

    /// <summary>The model certainly did not begin to work on the question.</summary>
    public bool IsFree { get; init; }
}

/// <summary>The model is away for longer than anyone wants to wait silently. The question can be asked again when it is back.</summary>
public sealed class LlmAwayException() : LlmException(Explanation)
{
    public const string Explanation = "The hub's LLM cannot be reached: the hub is not connected, or has an older version of Quibbon. The investigation starts when it is back.";

    /// <summary>After this, people are told.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);
}

/// <summary>
/// A model that answers one prompt with text. That is all a model can do here: no provider gets tools, so there is nothing it could
/// run by itself, and every provider, down to a small local model, works the same way.
/// </summary>
public interface ILanguageModel
{
    /// <exception cref="LlmException">There is no answer.</exception>
    Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation);

    /// <summary>How many tokens the model can hold, question and answer together. 0: nobody said.</summary>
    int ContextTokens => 0;

    /// <summary>Since when the model is away, if it is. Only one on another machine that comes and goes ever is.</summary>
    DateTimeOffset? AwaySince => null;

    Task WhenHereAsync(CancellationToken cancellation) => Task.CompletedTask;

    /// <summary>Whether what it suggests may run without a person, if the settings allow that for the action.</summary>
    bool MayStartActions => true;
}

/// <summary>Lets several users of one LLM take turns, answer by answer. A local one would only get slower by working on several.</summary>
public sealed class TakingTurns(ILanguageModel model, SemaphoreSlim turn) : ILanguageModel
{
    public int ContextTokens => model.ContextTokens;

    public async Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
    {
        await turn.WaitAsync(cancellation);
        try
        {
            return await model.AnswerAsync(request, cancellation);
        }
        finally
        {
            turn.Release();
        }
    }
}
