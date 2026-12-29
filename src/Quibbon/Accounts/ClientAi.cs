using System.Globalization;
using Quibbon.Fleet;
using Quibbon.Llm;

namespace Quibbon.Accounts;

/// <summary>The hub gives no AI here, for a reason that everybody who sees the problem may read.</summary>
public sealed class NoAiException : LlmException
{
    public NoAiException(string message) : base(message) => IsFree = true;
}

/// <summary>
/// The only place where the servers of a hub get AI. It asks before every single question whose server it is, and counts what the question used for that
/// client. Whatever else is to give AI to a server of a client goes through here too, and a test looks for ways around it.
/// </summary>
/// <param name="newModel">Makes one for each server, so that no server can change how it works for the others. Null: the hub has none.</param>
/// <param name="turn">See <see cref="TakingTurns"/>. The investigations of the hub itself take turns with these.</param>
public sealed class ClientAi(Hub hub, ClientBook clients, ClientUse use, AiCounting counting, Func<ILanguageModel>? newModel, SemaphoreSlim turn, ILogger<ClientAi> logger)
{
    /// <summary>Few characters for a token, and a long answer, because an estimate should not be too low.</summary>
    private const int CharactersPerToken = 3, AnswerTokens = 2000;

    private readonly Lazy<ILanguageModel?> _forHub = new(() => newModel?.Invoke());

    /// <summary>For the questions of one server.</summary>
    public ILanguageModel For(Member member) => new Lent(this, newModel?.Invoke(), () => ClientOf(member));

    /// <summary>For an investigation of the hub about one server, such as why its website cannot be reached from outside.</summary>
    /// <returns>Null when it is about no server of a client.</returns>
    public ILanguageModel? ForProblem(string server) => hub.Find(server) is { } member && hub.ClientOf(server).Length > 0 ? new Lent(this, _forHub.Value, () => ClientOf(member)) : null;

    /// <returns>Null: it belongs to the team.</returns>
    private Client? ClientOf(Member member)
    {
        var id = hub.ClientOf(member.Name);
        // Another server may have its name by now.
        if (hub.Find(member.Name) != member) throw new NoAiException("This server is not on the hub any more.");
        return id.Length == 0 ? null : clients.Find(id) ?? throw new NoAiException("This server belongs to a client that the hub does not know, so it gets no AI.");
    }

    private sealed class Lent(ClientAi ai, ILanguageModel? model, Func<Client?> clientNow) : ILanguageModel
    {
        public int ContextTokens => model?.ContextTokens ?? 0;

        public Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation) =>
            model is null ? throw new NoAiException("The hub has no LLM. Choose one in the settings of the hub, or one for this server.") : ai.AnswerAsync(model, clientNow, request, cancellation);
    }

    private async Task<LlmAnswer> AnswerAsync(ILanguageModel model, Func<Client?> clientNow, LlmRequest request, CancellationToken cancellation)
    {
        await turn.WaitAsync(cancellation);
        try
        {
            // Only now, because everything may have changed while it waited.
            return clientNow() is { } client ? await CountAsync(model, client, request, cancellation) : await model.AnswerAsync(request, cancellation);
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task<LlmAnswer> CountAsync(ILanguageModel model, Client client, LlmRequest request, CancellationToken cancellation)
    {
        var read = (request.System.Length + request.Prompt.Length + request.Schema.ToJsonString().Length) / CharactersPerToken + 1;
        // As if all of it was new and is kept in a cache, which is the most that it can cost.
        var estimate = new TokenUse(read, AnswerTokens) { CacheWritten = read };
        var place = use.Take(client, counting.Count(estimate)) ?? throw new NoAiException(UsedUp(client));
        // What stays when nobody says more, such as after a connection that broke, or when the hub stops.
        var (used, isEstimated, isFree) = (estimate, true, false);
        try
        {
            var answer = await model.AnswerAsync(request, cancellation);
            (used, isEstimated) = (answer.Use ?? new TokenUse(read, answer.Text.Length / CharactersPerToken + 1), answer.Use is null);
            return answer;
        }
        catch (LlmException e)
        {
            (used, isEstimated, isFree) = (e.Use ?? estimate, e.Use is null, e.IsFree);
            throw;
        }
        finally
        {
            Settle(place, isFree ? null : counting.Count(used), isEstimated);
        }
    }

    private void Settle(ClientUse.Place place, long? counted, bool isEstimated)
    {
        try
        {
            use.Settle(place, counted, isEstimated);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The answer is there and paid for. The file still has the estimate.
            logger.LogError("What the AI used could not be written down: {Error}", e.Message);
        }
    }

    /// <summary>Everybody who sees the problem reads this, so it has no numbers.</summary>
    private string UsedUp(Client client) => client.AmountIn(use.Month) == 0 ? "The hub gives no AI to this server." : $"The AI of this month is used up. It is back on {Day(use.Of(client.Id).ResetsOn)}.";

    /// <summary>The same everywhere, because it is a day in UTC.</summary>
    internal static string Day(DateOnly day) => day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) + " (UTC)";
}
