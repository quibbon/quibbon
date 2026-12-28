using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Quibbon.Setup;

namespace Quibbon.Tests;

public class ConnectTests
{
    private const string Token = "sk-ant-oat01-only-for-this-test-0123456789", Key = "sk-ant-api03-only-for-this-test-0123456789", Bot = "123456:only-for-this-test-0123456789-abcdef";

    private const string Written = """
        {
          // The LLM, "llm": { "provider": "no" }
          "llm": {
            "baseUrl": "http://localhost:11434/v1", // local
            "Provider": "openai",
            "model": "qwen3:8b", /* größer */
          },
          "monitor": { "telegram": { "chatId": 7 } },
          "telegram": {
            "chatId": 0
          },
        }
        """;

    private TempFolder _folder = null!;
    private string _path = null!;
    private StringWriter _out = null!;

    [SetUp]
    public void Start()
    {
        _folder = new TempFolder();
        _path = _folder.File("quibbon.json", Written);
        _folder.File("quibbon.env", "OTHER=1\nQUIBBON_TELEGRAM__TOKEN=old");
        _folder.File("bin/claude");
        _out = new StringWriter();
    }

    [TearDown]
    public void Stop()
    {
        _folder.Dispose();
        _out.Dispose();
    }

    private string Environment => File.ReadAllText(ConnectCommand.EnvironmentFor(_path));

    private Settings Read() => new ConfigurationBuilder().AddJsonFile(_path).Build().Get<Settings>()!;

    private Terminal Person(string secret, params string?[] answers)
    {
        var left = new Queue<string?>(answers);
        return new Terminal(q => { _out.WriteLine(q); return left.Dequeue(); }, _ => secret, _out);
    }

    private int SetClaude(string secret, string model = "") => SetAi(null, onlyClaude: true, secret, model);

    /// <summary>What ran with the account of the service, and what it got to read.</summary>
    private readonly List<(string Command, string? Input)> _ran = [];
    private int _isOut;

    private int SetAi(HttpMessageHandler? web, bool onlyClaude, string secret, params string?[] answers) => SetAi(web, onlyClaude, false, secret, answers);

    private int SetAi(HttpMessageHandler? web, bool onlyClaude, bool hasHub, string secret, params string?[] answers)
    {
        using var http = new HttpClient(web ?? new Ollama(null));
        int Run(IReadOnlyList<string> command, string? input)
        {
            _ran.Add((string.Join(' ', command.Skip(1)), input));
            return command[^1] == "status" ? _isOut : 0;
        }

        return AiCommand.RunAsync(_path, Person(secret, answers), new AiTools([Path.Combine(_folder.Path, "bin")], http, Run, hasHub), onlyClaude, default).GetAwaiter().GetResult();
    }

    /// <param name="context">How much the model gets. Null: nobody is there.</param>
    private sealed class Ollama(int? context) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (context is null) throw new HttpRequestException("Connection refused");
            Calls.Add($"{request.RequestUri} {request.Headers.Authorization}".Trim());
            var answer = request.RequestUri!.AbsolutePath switch
            {
                "/api/tags" => """{"models":[{"name":"qwen3:8b"},{"name":"gemma4:e4b"}]}""",
                "/api/generate" => """{"done":true}""",
                "/api/ps" => $$"""{"models":[{"name":"gemma4:e4b","context_length":{{context}}}]}""",
                "/v1/models" => """{"data":[{"id":"gemma4:e4b"},{"id":"qwen3:8b"}]}""",
                _ => null,
            };
            return Task.FromResult(new HttpResponseMessage(answer is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(answer ?? "") });
        }
    }

    [TestCase("""{}""", """{ "telegram": { "chatId": 5 } }""")]
    [TestCase("""{ "telegram": {} }""", """{ "telegram": { "chatId": 5 } }""")]
    [TestCase("""{ "telegram": { "account": "anna" } }""", """{ "telegram": { "chatId": 5, "account": "anna" } }""")]
    [TestCase("""{ "llm": {} }""", """{ "telegram": { "chatId": 5 }, "llm": {} }""")]
    [TestCase("""{ "llm": { "telegram": { "chatId": 1 } }, "Telegram": { "ChatId": -3 } }""", """{ "llm": { "telegram": { "chatId": 1 } }, "Telegram": { "ChatId": 5 } }""")]
    public void One_value_changes_and_the_rest_stays(string before, string after) =>
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(SettingsText.Set(before, "telegram", "chatId", "5")), JsonNode.Parse(after)), Is.True, SettingsText.Set(before, "telegram", "chatId", "5"));

    [Test]
    public void Comments_stay_as_they_were()
    {
        Assert.That(SettingsText.Set(Written, "llm", "model", "\"x\""), Is.EqualTo(Written.Replace("\"qwen3:8b\"", "\"x\"", StringComparison.Ordinal)));
        Assert.That(SettingsText.Get(Written, "telegram", "chatId"), Is.EqualTo("0"));
        Assert.That(SettingsText.Get(Written, "llm", "cliPath"), Is.Null);
        Assert.That(() => SettingsText.Set("{ \"llm\": 1 }", "llm", "model", "1"), Throws.InstanceOf<JsonException>());
    }

    [Test]
    public void A_token_of_Claude_Code_and_a_key_choose_their_provider()
    {
        Assert.That(SetClaude($" CLAUDE_CODE_OAUTH_TOKEN={Token}\r"), Is.Zero);
        Assert.That((Read().Llm.Provider, Read().Llm.Model), Is.EqualTo(("claude-cli", "haiku")));
        Assert.That(Environment, Is.EqualTo($"OTHER=1\nQUIBBON_TELEGRAM__TOKEN=old\nCLAUDE_CODE_OAUTH_TOKEN={Token}\n"));

        // A second time keeps the model that was chosen, and there is one token only.
        Assert.That(SetClaude(Token, "opus"), Is.Zero);
        Assert.That(SetClaude(Token + "2"), Is.Zero);
        Assert.That(Read().Llm.Model, Is.EqualTo("opus"));
        Assert.That(Environment, Does.EndWith($"old\nCLAUDE_CODE_OAUTH_TOKEN={Token}2\n"));

        Assert.That(SetClaude(Key, "claude-x-1"), Is.Zero);
        Assert.That((Read().Llm.Provider, Read().Llm.Model), Is.EqualTo(("claude", "claude-x-1")));
        Assert.That(Environment, Does.Contain($"\nQUIBBON_LLM__APIKEY={Key}\n"));
        Assert.That(_out.ToString() + File.ReadAllText(_path), Does.Not.Contain("only-for-this-test"));
    }

    [TestCase("something", "")]
    [TestCase("sk-ant-oat01-short", "")]
    [TestCase("sk-ant-oat01-only-for-this-test-0123456789\"; x", "")]
    [TestCase(Token, "two words")]
    public void What_is_no_token_changes_nothing(string secret, string model)
    {
        Assert.That(SetClaude(secret, model), Is.EqualTo(1));
        Assert.That(File.ReadAllText(_path), Is.EqualTo(Written));
        Assert.That(Environment, Does.Not.Contain("CLAUDE"));
    }

    [Test]
    public void Without_Claude_Code_a_token_is_not_taken()
    {
        File.Delete(Path.Combine(_folder.Path, "bin", "claude"));
        Assert.That(SetClaude(Token), Is.EqualTo(1));
        Assert.That(SetClaude(Key), Is.Zero);
    }

    [TestCase(4096, 4096, true)]
    [TestCase(32768, 32768, false)]
    [TestCase(2048, 0, true)]
    public void A_local_model_gets_as_much_as_it_can_read(int context, int kept, bool warns)
    {
        _folder.File("quibbon.env", "QUIBBON_LLM__APIKEY=of-another-ai");
        using var web = new Ollama(context);
        Assert.That(SetAi(web, false, "", "9", "3", "1"), Is.Zero);
        var llm = Read().Llm;
        Assert.That((llm.Provider, llm.Model, llm.BaseUrl, llm.ContextTokens, llm.TimeoutSeconds), Is.EqualTo(("openai", "gemma4:e4b", "http://localhost:11434/v1", kept, 900)));
        // The key of another AI does not go to this one.
        Assert.That(Environment, Is.Empty);
        Assert.That(_out.ToString().Contains("OLLAMA_CONTEXT_LENGTH", StringComparison.Ordinal), Is.EqualTo(warns));

        // What belongs to the local model does not limit the next one.
        Assert.That(SetClaude(Token), Is.Zero);
        Assert.That(Read().Llm.ContextTokens, Is.Zero);
    }

    [Test]
    public void Another_address_gets_its_key_and_shows_its_models()
    {
        using var web = new Ollama(8000);
        Assert.That(SetAi(web, false, "the-key", "4", "https://ai.test/", "2"), Is.Zero);
        Assert.That((Read().Llm.BaseUrl, Read().Llm.Model), Is.EqualTo(("https://ai.test/v1", "qwen3:8b")));
        Assert.That(Environment, Does.EndWith("QUIBBON_LLM__APIKEY=the-key\n"));
        Assert.That(web.Calls.Where(c => c.Contains("the-key", StringComparison.Ordinal)), Is.EqualTo(new[] { "https://ai.test/v1/models Bearer the-key" }));
        Assert.That(_out.ToString(), Does.Not.Contain("the-key"));
    }

    [TestCase("4", "ftp://ai.test")]
    [TestCase("4", "https://name:password@ai.test")]
    [TestCase("4", "http://ai.test")]
    [TestCase("3", null)]
    [TestCase("", null)]
    public void What_does_not_work_changes_nothing(string number, string? address)
    {
        Assert.That(SetAi(null, false, "", number, address), Is.EqualTo(1));
        Assert.That(File.ReadAllText(_path), Is.EqualTo(Written));
        Assert.That(Environment, Does.EndWith("=old"));
    }

    [Test]
    public void Codex_signs_in_for_the_service()
    {
        Assert.That(SetAi(null, false, "", "2"), Is.EqualTo(1), "Codex is not there.");
        _folder.File("bin/codex");
        _isOut = 1;
        Assert.That(SetAi(null, false, "", "2", "1", ""), Is.Zero);
        Assert.That(SetAi(null, false, Key, "2", "2", "gpt-x"), Is.Zero);
        Assert.That((Read().Llm.Provider, Read().Llm.Model), Is.EqualTo(("codex-cli", "gpt-x")));
        _isOut = 0;
        Assert.That(SetAi(null, false, "", "2", "", ""), Is.Zero);
        Assert.That(Read().Llm.Model, Is.EqualTo("gpt-x"));
        Assert.That(_ran, Is.EqualTo(new[] { ("login status", null), ("login --device-auth", null), ("login status", null), ("login --with-api-key", Key), ("login status", (string?)null) }));
        // Codex keeps its key itself.
        Assert.That(Environment, Does.EndWith("=old"));
    }

    [Test]
    public void The_hub_is_only_a_choice_on_a_server_that_joined_one()
    {
        Assert.That(SetAi(null, false, false, "", "5"), Is.Zero);
        Assert.That(Read().Llm.Provider, Is.EqualTo("none"));
        Assert.That(SetAi(null, false, true, "", "5"), Is.Zero);
        Assert.That(Read().Llm.Provider, Is.EqualTo("hub"));
    }

    /// <summary>Telegram with three people who wrote: in a group, a stranger, and the administrator.</summary>
    private sealed class Telegram(int status = 200) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add($"{request.RequestUri!.AbsolutePath.Split('/')[^1]} {await request.Content!.ReadAsStringAsync(cancellationToken)}");
            var result = Calls[^1].Split(' ')[0] switch
            {
                "getMe" => """{"username":"shop_bot"}""",
                "getUpdates" when Calls[^1].Contains("\"offset\":0", StringComparison.Ordinal) => """
                    [{"update_id":7,"message":{"chat":{"id":-5,"type":"group","title":"all"}}}, {"update_id":8,"message":{"chat":{"id":41,"type":"private","first_name":"Eve"}}},
                     {"update_id":9,"message":{"chat":{"id":42,"type":"private","first_name":"Anna","username":"anna"}}}]
                    """,
                "getUpdates" => "[]",
                _ => """{"message_id":1}""",
            };
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(status == 200 ? $$"""{"ok":true,"result":{{result}}}""" : """{"ok":false,"description":"no"}""", Encoding.UTF8, "application/json") };
        }
    }

    private async Task<int> SetTelegramAsync(Telegram telegram, string token, params string?[] answers)
    {
        using var http = new HttpClient(telegram) { BaseAddress = new Uri("https://telegram.test/") };
        return await ConnectCommand.SetTelegramAsync(_path, Person(token, answers), http, TimeSpan.FromMilliseconds(300), default);
    }

    [Test]
    public async Task The_chat_is_the_one_that_the_administrator_confirms()
    {
        using var telegram = new Telegram();
        Assert.That(await SetTelegramAsync(telegram, Bot, "", "y"), Is.Zero);
        Assert.That(Read().Telegram.ChatId, Is.EqualTo(42));
        Assert.That(Environment, Is.EqualTo($"OTHER=1\nQUIBBON_TELEGRAM__TOKEN={Bot}\n"));
        Assert.That(_out.ToString(), Does.Contain("Anna @anna wrote").And.Contain("Eve wrote").And.Not.Contain("only-for-this-test"));
        Assert.That(telegram.Calls.Count(c => c.StartsWith("sendMessage", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(telegram.Calls[^1], Does.Contain("\"chat_id\":42"));
    }

    [Test]
    public async Task Without_a_yes_or_a_right_token_nothing_changes()
    {
        using var telegram = new Telegram();
        Assert.That(await SetTelegramAsync(telegram, Bot, "n", "no"), Is.EqualTo(1));
        Assert.That(await SetTelegramAsync(telegram, "123:short"), Is.EqualTo(1));
        Assert.That(telegram.Calls, Has.None.StartsWith("sendMessage"));
        using var refuses = new Telegram(401);
        Assert.That(await SetTelegramAsync(refuses, Bot), Is.EqualTo(1));
        Assert.That(File.ReadAllText(_path), Is.EqualTo(Written));
        Assert.That(Environment, Does.EndWith("=old"));
    }
}
