using System.Security.Cryptography;
using Guardkeep.Llm;

namespace Guardkeep.Fleet;

/// <summary>A question for the LLM of the hub.</summary>
public sealed record Question(string Id, LlmRequest Request);

/// <summary>
/// The LLM of the hub, used by a server that has none of its own. The server never calls the hub: the hub asks for the next question and
/// brings the answer, which is text like that of any other LLM. The server still plans, checks and limits everything itself.
/// </summary>
/// <param name="manage">Whether the hub may manage this server. If not, its LLM must not start an action either.</param>
public sealed class HubModel(bool manage, TimeProvider clock) : ILanguageModel
{
    private static readonly TimeSpan LongestAnswer = TimeSpan.FromHours(1);

    private sealed record Waiting(Question Question, TaskCompletionSource<LlmAnswer> Answer);

    private readonly Lock _lock = new();
    private readonly List<Waiting> _waiting = [];
    private TaskCompletionSource _asked = NewSignal(), _here = NewSignal();
    private string _hubsModel = "";
    private int _contextTokens;

    private DateTimeOffset? _awaySince = clock.GetUtcNow();

    public DateTimeOffset? AwaySince
    {
        get
        {
            lock (_lock) return _awaySince;
        }
    }

    public bool MayStartActions => manage;

    public int ContextTokens
    {
        get
        {
            lock (_lock) return _contextTokens;
        }
    }

    /// <summary>For the dashboard.</summary>
    public string Description => AwaySince is not null ? "the hub's, which is not connected" : $"the hub's ({_hubsModel})";

    public Task WhenHereAsync(CancellationToken cancellation)
    {
        lock (_lock) return _here.Task.WaitAsync(cancellation);
    }

    public async Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
    {
        var waiting = new Waiting(new Question(RandomNumberGenerator.GetHexString(16, lowercase: true), request), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_lock)
        {
            _waiting.Add(waiting);
            _asked.TrySetResult();
        }

        try
        {
            var started = clock.GetUtcNow();
            while (await Task.WhenAny(waiting.Answer.Task, Task.Delay(TimeSpan.FromSeconds(1), cancellation)) != waiting.Answer.Task)
            {
                cancellation.ThrowIfCancellationRequested();
                // The hub asks again after a short break, and gets the same question.
                if (clock.GetUtcNow() - AwaySince > LlmAwayException.Patience) throw new LlmAwayException();
                if (clock.GetUtcNow() - started > LongestAnswer) throw new LlmException("The hub's LLM did not answer within an hour.");
            }

            return await waiting.Answer.Task;
        }
        finally
        {
            lock (_lock) _waiting.Remove(waiting);
        }
    }

    /// <summary>The hub asks what there is to answer. A question stays until its answer is here.</summary>
    /// <param name="hubsModel">What the hub says about its LLM.</param>
    /// <param name="contextTokens">What it can hold, or 0 when the hub does not say.</param>
    /// <returns>Null when there was nothing for the given time.</returns>
    public async Task<Question?> NextAsync(string hubsModel, int contextTokens, TimeSpan patience, CancellationToken cancellation)
    {
        Task asked;
        lock (_lock)
        {
            (_hubsModel, _contextTokens, _awaySince) = (Text.OneLine(hubsModel, 80), contextTokens, null);
            _here.TrySetResult();
            if (_waiting.Count > 0) return _waiting[0].Question;
            if (_asked.Task.IsCompleted) _asked = NewSignal();
            asked = _asked.Task;
        }

        try
        {
            await asked.WaitAsync(patience, cancellation);
        }
        catch (TimeoutException)
        {
            return null;
        }

        lock (_lock) return _waiting.FirstOrDefault()?.Question;
    }

    /// <returns>False when nobody waits for this answer any more.</returns>
    public bool Give(string id, string answer, bool failed, TokenUse? use = null)
    {
        lock (_lock)
        {
            if (_waiting.Find(w => w.Question.Id == id) is not { } waiting) return false;
            return failed ? waiting.Answer.TrySetException(new LlmException(Text.OneLine(answer, 300))) : waiting.Answer.TrySetResult(new LlmAnswer(answer, use));
        }
    }

    /// <summary>The connection to the hub ended.</summary>
    public void Leave()
    {
        lock (_lock)
        {
            _awaySince ??= clock.GetUtcNow();
            if (_here.Task.IsCompleted) _here = NewSignal();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
