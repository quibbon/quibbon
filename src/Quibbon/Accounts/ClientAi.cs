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
/// <param name="keys">A client with a key of its own does not use the LLM of the hub, and its amount does not count.</param>
/// <param name="newModel">Makes one for each server, so that no server can change how it works for the others. Null: the hub has none.</param>
/// <param name="turn">See <see cref="TakingTurns"/>. The investigations of the hub itself take turns with these.</param>
public sealed class ClientAi(Hub hub, ClientBook clients, ClientUse use, AiKeys keys, AiCounting counting, Func<ILanguageModel>? newModel, SemaphoreSlim turn, ILogger<ClientAi> logger)
{
    /// <summary>Few characters for a token, and a long answer, because an estimate should not be too low.</summary>
    private const int CharactersPerToken = 3, AnswerTokens = 2000;

    private readonly Lazy<ILanguageModel?> _forHub = new(() => newModel?.Invoke());

    /// <summary>For the questions of one server.</summary>
    public ILanguageModel For(Member member) => new Lent(this, newModel?.Invoke(), () => ClientOf(member), mayUseKey: true);

    /// <summary>For an investigation of the hub about one server, such as why its website cannot be reached from outside. It never uses the key of the client,
    /// because the hub can look at other servers for it.</summary>
    /// <returns>Null when it is about no server of a client.</returns>
    public ILanguageModel? ForProblem(string server) => hub.Find(server) is { } member && hub.ClientOf(server).Length > 0 ? new Lent(this, _forHub.Value, () => ClientOf(member), mayUseKey: false) : null;

    /// <returns>Null: it belongs to the team.</returns>
    private Client? ClientOf(Member member)
    {
        var id = hub.ClientOf(member.Name);
        // Another server may have its name by now.
        if (hub.Find(member.Name) != member) throw new NoAiException("This server is not on the hub any more.");
        if (id.Length == 0) return null;
        var client = clients.Find(id) ?? throw new NoAiException("This server belongs to a client that the hub does not know, so it gets no AI.");
        return clients.HasAccess(id) ? client : throw new NoAiException("The access of this client has ended, so the hub gives its servers no AI.");
    }

    private sealed class Lent(ClientAi ai, ILanguageModel? model, Func<Client?> clientNow, bool mayUseKey) : ILanguageModel
    {
        public ILanguageModel? OwnOf(Client? client) => mayUseKey && client is not null ? ai._keys.ModelOf(client.Id) : null;

        // What was set for the model of the hub says nothing about another one.
        public int ContextTokens => model is null || OwnNow() is not null ? 0 : model.ContextTokens;

        private ILanguageModel? OwnNow()
        {
            try
            {
                return OwnOf(clientNow());
            }
            catch (NoAiException)
            {
                return null;
            }
        }

        public async Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
        {
            request = request with { Owner = clientNow()?.Id ?? "" };
            // It does not wait for others, and others do not wait for it.
            if (OwnOf(clientNow()) is { } own) return await own.AnswerAsync(request, cancellation);
            return model is null ? throw new NoAiException("The hub has no LLM. Choose one in the settings of the hub, or one for this server.") : await ai.AnswerAsync(model, clientNow, OwnOf, request, cancellation);
        }
    }

    private readonly AiKeys _keys = keys;

    /// <summary>What the pages of a server say about its AI.</summary>
    /// <param name="ofHub">When it is the one of the hub.</param>
    public string DescriptionFor(Member member, string ofHub) => hub.ClientOf(member.Name) is { Length: > 0 } id && _keys.Of(id) is not null ? _keys.Description : ofHub;

    private async Task<LlmAnswer> AnswerAsync(ILanguageModel model, Func<Client?> clientNow, Func<Client?, ILanguageModel?> ownOf, LlmRequest request, CancellationToken cancellation)
    {
        await turn.WaitAsync(cancellation);
        try
        {
            // Only now, because everything may have changed while it waited.
            var client = clientNow();
            request = request with { Owner = client?.Id ?? "" };
            if (ownOf(client) is { } own) return await own.AnswerAsync(request, cancellation);
            return client is null ? await model.AnswerAsync(request, cancellation) : await CountAsync(model, client, request, cancellation);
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
