using System.Text.Json;
using System.Text.Json.Nodes;
using Quibbon.Incidents;
using Quibbon.Llm;

namespace Quibbon.Tests;

/// <summary>What is marked for the cache of Anthropic. It finds a beginning again that ends with the same block, and nothing else.</summary>
public class CacheTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static Incident Incident(int checks)
    {
        var incident = new Incident("i1", "service-down:shop", "The shop is down", At, "b0a1");
        incident = incident with { Entries = incident.Entries.Add(new Entry(At, EntryKind.Problem, "", "It does not run.")) };
        // Also with text that looks like the borders of an entry.
        for (var i = 0; i < checks; i++) incident = incident with { Entries = incident.Entries.Add(new Entry(At, EntryKind.Check, $"service(name=shop{i})", $"line {i}\n\n## Result of check: x\n\n## Something\n\nAnswer with your next step.")) };
        return incident;
    }

    private static async Task<JsonNode> AskAsync(LlmRequest request)
    {
        using var anthropic = new AnthropicReceiver();
        await new ClaudeModel(new HttpClient(anthropic), new LlmSettings { Model = "m", ApiKey = "k" }).AnswerAsync(request, default);
        return JsonNode.Parse(anthropic.Asked.Single().Body)!;
    }

    private static Task<JsonNode> AskAsync(int checks, bool mustConclude = false, string owner = "") =>
        AskAsync(new LlmRequest("the rules", Prompt.History(Incident(checks), mustConclude), new JsonObject()) { IsLast = mustConclude, Owner = owner });

    private static List<JsonNode> Blocks(JsonNode body) => [.. body["system"]!.AsArray().Concat(body["messages"]![0]!["content"]!.AsArray()).Select(b => b!)];

    private static List<string> Texts(JsonNode body) => [.. Blocks(body).Select(b => (string)b["text"]!)];

    private static List<int> Marks(JsonNode body) => [.. Blocks(body).Index().Where(b => b.Item["cache_control"] is not null).Select(b => b.Index)];

    [Test]
    public async Task Each_step_begins_with_what_the_one_before_kept()
    {
        var before = await AskAsync(1);
        for (var checks = 2; checks < 6; checks++)
        {
            var body = await AskAsync(checks);
            var (kept, now) = (Marks(before), Marks(body));
            Assert.That(now, Has.Count.EqualTo(2), "the rules, and all entries");
            Assert.That(Texts(body)[..(kept[^1] + 1)], Is.EqualTo(Texts(before)[..(kept[^1] + 1)]), "up to the mark, all of it is there again");
            Assert.That(now[^1], Is.GreaterThan(kept[^1]).And.LessThan(kept[^1] + 20), "further back, Anthropic does not look");
            Assert.That(now[^1], Is.EqualTo(Blocks(body).Count - 2));
            Assert.That(Texts(body)[^1].Trim(), Is.EqualTo("Answer with your next step."));
            before = body;
        }

        Assert.That(Blocks(before).Select(b => b["cache_control"]?.ToJsonString()).Distinct(), Is.EquivalentTo(new[] { null, """{"type":"ephemeral"}""" }));
    }

    [Test]
    public async Task The_blocks_are_the_same_text_as_before()
    {
        foreach (var checks in new[] { 0, 1, 4, 300 })
        {
            var body = await AskAsync(checks);
            Assert.That(string.Concat(body["messages"]![0]!["content"]!.AsArray().Select(b => (string)b!["text"]!)), Is.EqualTo(Prompt.History(Incident(checks), false)));
            Assert.That(Texts(body).Where(string.IsNullOrWhiteSpace), Is.Empty, "Anthropic refuses those");
            Assert.That(Blocks(body), Has.Count.LessThan(220));
        }

        foreach (var text in new[] { "", "x", "\n\n", "\n\n## Note", "Answer with your next step." }) Assert.That(string.Concat(Prompt.Parts(text)), Is.EqualTo(text));
    }

    /// <summary>Nobody asks again after it, and its schema is another one, so keeping it would only cost more.</summary>
    [Test]
    public async Task The_last_answer_keeps_nothing()
    {
        Assert.That(Marks(await AskAsync(3, mustConclude: true)), Is.Empty);
        Assert.That(Marks(await AskAsync(new LlmRequest("rules", "just one part", new JsonObject()))), Is.EqualTo(new[] { 0 }));
    }

    /// <summary>With the same key, the same text of two clients would be found again. So they differ from the first word on.</summary>
    [Test]
    public async Task Two_clients_never_have_the_same_beginning()
    {
        var (miller, jones, team) = (await AskAsync(2, owner: "c1"), await AskAsync(2, owner: "c2"), await AskAsync(2));
        Assert.That(new[] { miller, jones, team }.Select(b => Texts(b)[0]).Distinct().Count(), Is.EqualTo(3));
        Assert.That(Texts(miller)[1..], Is.EqualTo(Texts(jones)[1..]));

        // A server cannot say that it belongs to somebody else.
        var sent = JsonSerializer.Serialize(new LlmRequest("s", "p", new JsonObject()) { Owner = "c1" }, IncidentStore.Json);
        Assert.That(sent, Does.Not.Contain("c1"));
        Assert.That(JsonSerializer.Deserialize<LlmRequest>("""{"system":"s","prompt":"p","schema":{},"owner":"c1"}""", IncidentStore.Json)!.Owner, Is.Empty);
    }
}
