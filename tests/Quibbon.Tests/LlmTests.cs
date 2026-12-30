using System.Net;
using System.Text.Json.Nodes;
using Quibbon.Incidents;
using Quibbon.Llm;
using Quibbon.Platform;
using Quibbon.Probes;

namespace Quibbon.Tests;

public class LlmTests
{
    private static readonly LlmRequest Request = new("system", "prompt", NextStep.Schema([new FakeProbe("overview", "")], [], false));

    private sealed class FakeServer(params (int Status, string Body)[] answers) : HttpMessageHandler
    {
        private readonly Queue<(int Status, string Body)> _answers = new(answers);

        public List<(HttpRequestMessage Message, JsonNode Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!));
            var (status, body) = _answers.Dequeue();
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        }
    }

    [Test]
    public async Task A_custom_url_is_used_and_a_server_without_schemas_still_works()
    {
        var server = new FakeServer((400, """{"error":{"message":"response_format"}}"""), (200, """{"choices":[{"message":{"content":"hi"}}]}"""), (200, """{"choices":[{"message":{"content":"again"}}]}"""));
        var model = new OpenAiCompatibleModel(new HttpClient(server), new LlmSettings { BaseUrl = "http://llm.local:8080/v1/", Model = "m", ApiKey = "k" });

        Assert.That((await model.AnswerAsync(Request, default)).Text, Is.EqualTo("hi"));
        Assert.That((await model.AnswerAsync(Request, default)).Text, Is.EqualTo("again"));

        Assert.That(server.Requests[0].Message.RequestUri!.ToString(), Is.EqualTo("http://llm.local:8080/v1/chat/completions"));
        Assert.That(server.Requests.Select(r => r.Body["response_format"] is not null), Is.EqualTo(new[] { true, false, false }), "it remembers");
        Assert.That(server.Requests.Select(r => r.Body["tools"]), Has.All.Null);
    }

    [Test]
    public async Task Claude_is_asked_with_a_schema_and_without_tools()
    {
        var server = new FakeServer((200, """{"stop_reason":"end_turn","content":[{"type":"thinking","thinking":""},{"type":"text","text":"{}"}]}"""), (200, """{"stop_reason":"max_tokens","content":[]}"""), (401, """{"error":{"message":"bad key"}}"""));
        var model = new ClaudeModel(new HttpClient(server), new LlmSettings { Model = "claude-opus-5-6", ApiKey = "k" });

        Assert.That((await model.AnswerAsync(Request, default)).Text, Is.EqualTo("{}"));
        Assert.That(server.Requests[0].Body["output_config"]!["format"]!["type"]!.ToString(), Is.EqualTo("json_schema"));
        Assert.That(server.Requests[0].Body["tools"], Is.Null);
        Assert.That(server.Requests[0].Message.Headers.GetValues("x-api-key"), Is.EqualTo(new[] { "k" }));
        Assert.That(() => model.AnswerAsync(Request, default), Throws.TypeOf<LlmException>().With.Message.Contains("max_tokens"));
        Assert.That(() => model.AnswerAsync(Request, default), Throws.TypeOf<LlmException>().With.Message.Contains("bad key"));
    }

    [Test]
    public async Task The_command_line_programs_run_without_their_tools()
    {
        var claude = new FakeRunner((_, _) => new ProcessResult(0, """{"is_error":false,"result":"x","structured_output":{"step":"diagnosis"}}""", ""));
        Assert.That((await new ClaudeCliModel(claude, new LlmSettings()).AnswerAsync(Request, default)).Text, Does.Contain("diagnosis"));
        var arguments = claude.Calls.Single().Arguments.ToList();
        Assert.That(arguments[arguments.IndexOf("--tools") + 1], Is.Empty);
        Assert.That(claude.Calls.Single().Input, Is.EqualTo("prompt"));

        var codex = new FakeRunner((_, a) =>
        {
            File.WriteAllText(a[a.ToList().IndexOf("--output-last-message") + 1], "{}");
            return new ProcessResult(0, "", "");
        });
        Assert.That((await new CodexCliModel(codex, new LlmSettings()).AnswerAsync(Request, default)).Text, Is.EqualTo("{}"));
        Assert.That(string.Join(' ', codex.Calls.Single().Arguments), Does.StartWith("exec --sandbox read-only --disable shell_tool"));
    }

    [Test]
    public void Answers_are_read_strictly_but_forgive_the_wrapping()
    {
        var step = NextStep.Parse("""
            Sure! ```json
            {"step":"check","check":"overview","check_arguments":[{"name":"a","value":"1"}]}
            ```
            """);
        Assert.That(step.Check, Is.EqualTo("overview"));
        Assert.That(step.CheckArguments["a"], Is.EqualTo("1"));
        Assert.That(NextStep.Parse("""{"step":"check","check":"x","check_arguments":{"lines":50}}""").CheckArguments["lines"], Is.EqualTo("50"));

        foreach (var bad in new[] { "no", "{", "[]", """{"step":"run"}""", """{"step":"check","check":"none"}""", """{"step":"diagnosis","summary":""}""" })
            Assert.That(() => NextStep.Parse(bad), Throws.TypeOf<FormatException>(), bad);
    }

    [Test]
    public void A_command_for_a_person_is_what_it_looks_like()
    {
        IReadOnlyList<ManualStep> Steps(string steps) => NextStep.Parse($$"""{"step":"diagnosis","summary":"x","steps":{{steps}}}""").Steps;
        Assert.That(Steps("""[{"text":"Switch it off.","command":" sudo systemctl disable thermald "},"Look again."]"""), Is.EqualTo(new[] { new ManualStep("Switch it off.", "sudo systemctl disable thermald"), new ManualStep("Look again.", "") }));
        // With a line break it would run as soon as it is pasted, and hidden characters show something else than what runs.
        foreach (var odd in new[] { "ls\\nrm -rf /", "ls \\u200b/", "ls\\u00a0/", new string('x', 501) })
            Assert.That(Steps($$"""[{"text":"a","command":"{{odd}}"}]""").Single().Command, Is.Empty, odd);
        Assert.That(Steps("null"), Is.Empty);
    }

    private static Incident Story(params Entry[] entries) => new("1", "disk:/", "Disk / is almost full", DateTimeOffset.UnixEpoch, "word") { Entries = [new Entry(DateTimeOffset.UnixEpoch, EntryKind.Problem, "", "It has 1 GB left."), .. entries] };

    private static Entry Result(string name, char what, int length = 8000) => new(DateTimeOffset.UnixEpoch, EntryKind.Check, name, "first " + new string(what, length) + " last");

    [Test]
    public void Old_results_are_shortened_before_the_newest()
    {
        var story = Story(Result("a", 'a'), Result("b", 'b'), Result("c", 'c'));
        Assert.That(Prompt.History(story, false), Does.Not.Contain("shortened"), "it fits");

        var text = Prompt.History(story, false, 12_000);
        Assert.That(text, Has.Length.LessThan(12_200).And.Contain("It has 1 GB left.").And.Contain(new string('c', 8000)));
        Assert.That(text.Split("(shortened)"), Has.Length.EqualTo(3), "a and b");
        Assert.That(text.Split("first "), Has.Length.EqualTo(4), "each keeps its beginning");
        Assert.That(text.Split(" last"), Has.Length.EqualTo(4), "and its end");
        Assert.That(Prompt.History(story, false, 12_000), Is.EqualTo(text));
    }

    [Test]
    public void However_much_there_is_it_fits([Values(4000, 9000, 30_000)] int room, [Values(1, 5, 50)] int results)
    {
        var story = Story([new Entry(DateTimeOffset.UnixEpoch, EntryKind.Note, "Notes", new string('n', 6000)), .. Enumerable.Range(0, results).Select(i => Result($"check {i}", 'x')), new Entry(DateTimeOffset.UnixEpoch, EntryKind.Person, "", new string('p', 4000))]);

        var text = Prompt.History(story, true, room);

        Assert.That(text, Has.Length.LessThan(room + 300).And.Contain("It has 1 GB left.").And.Contain("Message from the operator").And.EndsWith("with what you know."));
    }

    [Test]
    public void A_small_model_gets_what_it_can_hold()
    {
        var schema = new JsonObject();
        Assert.That(Prompt.RoomFor(0, "x", schema), Is.EqualTo(60_000), "nobody said");
        Assert.That(Prompt.RoomFor(1_000_000, "x", schema), Is.EqualTo(60_000), "more is only expensive");
        Assert.That(Prompt.RoomFor(8000, new string('x', 6000), schema), Is.EqualTo(6000 * 3 - 6002));
        Assert.That(() => Prompt.RoomFor(4000, new string('x', 6000), schema), Throws.TypeOf<LlmException>().With.Message.Contains("llm.contextTokens"));
    }

    [Test]
    public async Task What_an_answer_cost_is_read_from_every_kind_of_server()
    {
        var openai = new FakeServer((200, """{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":120,"completion_tokens":7,"total_tokens":127}}"""), (200, """{"choices":[{"message":{"content":"hi"}}]}"""), (200, """{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":"many"}}"""));
        var model = new OpenAiCompatibleModel(new HttpClient(openai), new LlmSettings { Model = "m" });
        Assert.That((await model.AnswerAsync(Request, default)).Use, Is.EqualTo(new TokenUse(120, 7)));
        Assert.That((await model.AnswerAsync(Request, default)).Use, Is.Null, "it does not say");
        Assert.That((await model.AnswerAsync(Request, default)).Use, Is.Null, "nonsense");

        const string usage = """{"input_tokens":10,"cache_creation_input_tokens":200,"cache_read_input_tokens":3000,"output_tokens":50}""";
        var claude = new FakeServer((200, $$"""{"stop_reason":"end_turn","content":[{"type":"text","text":"{}"}],"usage":{{usage}}}"""));
        Assert.That((await new ClaudeModel(new HttpClient(claude), new LlmSettings { Model = "m", ApiKey = "k" }).AnswerAsync(Request, default)).Use, Is.EqualTo(new TokenUse(3210, 50) { CacheRead = 3000, CacheWritten = 200 }));
        var cli = new FakeRunner((_, _) => new ProcessResult(0, $$"""{"is_error":false,"structured_output":{"step":"diagnosis"},"usage":{{usage}}}""", ""));
        Assert.That((await new ClaudeCliModel(cli, new LlmSettings()).AnswerAsync(Request, default)).Use, Is.EqualTo(new TokenUse(3210, 50) { CacheRead = 3000, CacheWritten = 200 }));
    }

    [Test]
    public void The_cost_adds_up_and_is_estimated_when_nobody_says()
    {
        var count = new TokenCount().Add(TokenCount.Of(Request, new LlmAnswer("x", new TokenUse(100, 10)))).Add(TokenCount.Of(Request, new LlmAnswer("x", new TokenUse(150, 20))));
        Assert.That(count, Is.EqualTo(new TokenCount(2, 250, 30)));
        var estimated = count.Add(TokenCount.Of(new LlmRequest(new string('s', 400), new string('p', 398), []), new LlmAnswer(new string('a', 40))));
        Assert.That(estimated, Is.EqualTo(new TokenCount(3, 450, 40, IsEstimated: true)));
    }

    [Test]
    public void Secrets_are_masked()
    {
        var text = Redactor.Redact("db_password=hunter2 Authorization: Bearer abcdefghijkl postgres://app:s3cret@db/x {\"apiKey\": \"abc\"} GET /?token=xyz&page=2 sk-ant-REDACTED normal 203.0.113.9");

        foreach (var secret in new[] { "hunter2", "abcdefghijkl", "s3cret", "\"abc\"", "xyz", "api03" }) Assert.That(text, Does.Not.Contain(secret));
        Assert.That(text, Does.Contain("page=2").And.Contain("normal 203.0.113.9").And.Contain("postgres://app:"));
    }

    [Test]
    public void Clients_are_counted_by_their_own_address_only()
    {
        var lines = Enumerable.Repeat("203.0.113.9 - - [x] \"GET / HTTP/1.1\" 200 5 \"-\" \"block 8.8.8.8\"", 3).Append("198.51.100.1 - - [x] \"GET /a HTTP/1.1\" 404 5").ToList();

        var text = TopClientsProbe.Count(lines, DateTimeOffset.UnixEpoch);

        Assert.That(text, Does.Contain("203.0.113.9: 3 requests; statuses 200×3"));
        Assert.That(text, Does.Not.Contain("8.8.8.8"));
    }

    [Test]
    public void Only_clients_of_the_last_day_are_counted_and_with_their_times()
    {
        var now = new DateTimeOffset(2026, 12, 30, 3, 0, 0, TimeSpan.Zero);
        static string Line(string address, string time) => $"{address} - - [{time} +0000] \"GET / HTTP/1.1\" 200 5 \"-\" \"x\"";
        string[] old = [Line("172.105.69.26", "25/Dec/2026:13:07:33"), Line("172.105.69.26", "25/Dec/2026:13:08:07")];

        var text = TopClientsProbe.Count([.. old, Line("203.0.113.9", "30/Dec/2026:01:00:00"), Line("203.0.113.9", "30/Dec/2026:02:30:00")], now);
        Assert.That(text, Does.Contain("4 lines examined, 2 requests in the last 24 hours").And.Contain("203.0.113.9: 2 requests from 2026-12-30 01:00:00Z to 2026-12-30 02:30:00Z"));
        Assert.That(text, Does.Not.Contain("172.105.69.26"));
        Assert.That(TopClientsProbe.Count(old, now), Does.Contain("0 requests in the last 24 hours"));
    }
}
