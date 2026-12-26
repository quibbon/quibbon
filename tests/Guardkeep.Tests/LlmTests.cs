using System.Net;
using System.Text.Json.Nodes;
using Guardkeep.Incidents;
using Guardkeep.Llm;
using Guardkeep.Platform;
using Guardkeep.Probes;

namespace Guardkeep.Tests;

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

        Assert.That(await model.AnswerAsync(Request, default), Is.EqualTo("hi"));
        Assert.That(await model.AnswerAsync(Request, default), Is.EqualTo("again"));

        Assert.That(server.Requests[0].Message.RequestUri!.ToString(), Is.EqualTo("http://llm.local:8080/v1/chat/completions"));
        Assert.That(server.Requests.Select(r => r.Body["response_format"] is not null), Is.EqualTo(new[] { true, false, false }), "it remembers");
        Assert.That(server.Requests.Select(r => r.Body["tools"]), Has.All.Null);
    }

    [Test]
    public async Task Claude_is_asked_with_a_schema_and_without_tools()
    {
        var server = new FakeServer((200, """{"stop_reason":"end_turn","content":[{"type":"thinking","thinking":""},{"type":"text","text":"{}"}]}"""), (200, """{"stop_reason":"max_tokens","content":[]}"""), (401, """{"error":{"message":"bad key"}}"""));
        var model = new ClaudeModel(new HttpClient(server), new LlmSettings { Model = "claude-opus-5-6", ApiKey = "k" });

        Assert.That(await model.AnswerAsync(Request, default), Is.EqualTo("{}"));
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
        Assert.That(await new ClaudeCliModel(claude, new LlmSettings()).AnswerAsync(Request, default), Does.Contain("diagnosis"));
        var arguments = claude.Calls.Single().Arguments.ToList();
        Assert.That(arguments[arguments.IndexOf("--tools") + 1], Is.Empty);
        Assert.That(claude.Calls.Single().Input, Is.EqualTo("prompt"));

        var codex = new FakeRunner((_, a) =>
        {
            File.WriteAllText(a[a.ToList().IndexOf("--output-last-message") + 1], "{}");
            return new ProcessResult(0, "", "");
        });
        Assert.That(await new CodexCliModel(codex, new LlmSettings()).AnswerAsync(Request, default), Is.EqualTo("{}"));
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

        var text = TopClientsProbe.Count(lines);

        Assert.That(text, Does.Contain("203.0.113.9: 3 requests; statuses 200×3"));
        Assert.That(text, Does.Not.Contain("8.8.8.8"));
    }
}
