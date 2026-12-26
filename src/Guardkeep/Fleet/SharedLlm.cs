using System.Globalization;
using Guardkeep.Llm;

namespace Guardkeep.Fleet;

/// <summary>
/// Lends the LLM of the hub to the servers without one. It fetches their questions, so no server can call the hub. An answer goes only to
/// the server that asked, and nothing of one question is kept for the next.
/// </summary>
/// <param name="description">Shown on the servers, so that people there know which LLM gets their log lines.</param>
/// <param name="newModel">Makes one for each server, so that no server can change how it works for the others. Null: the hub has none.</param>
public sealed class SharedLlm(Hub hub, HubSettings settings, string description, Func<ILanguageModel>? newModel, TimeProvider clock, ILogger<SharedLlm> logger) : BackgroundService
{
    // The system prompt and the schema can become arguments of a program, whose size is limited.
    private const int MaxPrompt = 200_000, MaxArgument = 100_000;

    private sealed class Guest(ILanguageModel? model)
    {
        public ILanguageModel? Model => model;
        public Queue<DateTimeOffset> Answers { get; } = [];
        public Task Running { get; set; } = Task.CompletedTask;
    }

    private readonly Dictionary<Member, Guest> _guests = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var members = hub.Members;
                foreach (var gone in _guests.Keys.Except(members).ToList()) _guests.Remove(gone);
                foreach (var member in members.Where(m => m is { Server: RemoteServer, IsOnline: true, Summary.UsesHubLlm: true }))
                {
                    if (!_guests.TryGetValue(member, out var guest)) _guests[member] = guest = new Guest(newModel?.Invoke());
                    if (guest.Running.IsCompleted) guest.Running = ServeAsync(member, guest, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            await Task.WhenAll(_guests.Values.Select(g => g.Running));
        }
    }

    /// <summary>Answers the questions of one server, one after the other, until its connection ends.</summary>
    private async Task ServeAsync(Member member, Guest guest, CancellationToken stoppingToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, member.Removed);
        try
        {
            while (true)
            {
                var next = await member.Server.CallAsync(new ServerRequest(ServerOperation.NextQuestion) { Text = description, Arguments = { [LocalServer.ContextTokens] = (guest.Model?.ContextTokens ?? 0).ToString(CultureInfo.InvariantCulture) } }, either.Token);
                if (!next.IsOk) return;
                if (next.Json.Length == 0) continue;
                var question = next.Read<Question>();
                var (answer, use, failed) = await ThinkAsync(member.Name, guest, question.Request, either.Token);
                await member.Server.CallAsync(new ServerRequest(ServerOperation.Answer, question.Id) { Text = answer, Failed = failed, Arguments = LocalServer.Write(use) }, either.Token);
                // A server that only causes errors must not keep the hub busy.
                if (failed) await Task.Delay(TimeSpan.FromSeconds(1), either.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // The hub stops, or the server was removed.
        }
        catch (Exception e)
        {
            logger.LogWarning("The LLM could not work for {Server}: {Error}", member.Name, e.Message);
        }
    }

    private async Task<(string Answer, TokenUse? Use, bool Failed)> ThinkAsync(string server, Guest guest, LlmRequest? request, CancellationToken cancellation)
    {
        if (guest.Model is null) return ("The hub has no LLM. Choose one in the settings of the hub, or one for this server.", null, true);
        // Only the questions of Guardkeep, not a free LLM for whoever took over a server. Whoever tries can still get around this, up to the limit.
        if (request is not { System: not null, Prompt: { Length: <= MaxPrompt }, Schema: not null } || !(request.System.StartsWith(Prompt.Opening, StringComparison.Ordinal) || request.System.StartsWith(Prompt.FormerOpening, StringComparison.Ordinal))
            || request.System.Length > MaxArgument || request.Schema.ToJsonString().Length > MaxArgument) return ("The hub does not accept this question.", null, true);

        var now = clock.GetUtcNow();
        while (guest.Answers.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromHours(1)) guest.Answers.Dequeue();
        if (guest.Answers.Count >= settings.MaxAnswersPerHour) return ($"The hub's LLM gives this server at most {settings.MaxAnswersPerHour} answers per hour (hub.maxAnswersPerHour).", null, true);
        guest.Answers.Enqueue(now);

        try
        {
            var answer = await guest.Model.AnswerAsync(request, cancellation);
            return (answer.Text, answer.Use, false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The reason can contain addresses in the network of the hub, which are none of the server's business.
            logger.LogWarning("The LLM gave {Server} no answer: {Error}", server, e.Message);
            return ("The hub's LLM gave no answer. The log of the hub has the reason.", null, true);
        }
    }
}
