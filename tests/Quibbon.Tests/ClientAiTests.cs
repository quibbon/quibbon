using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Llm;
using Quibbon.Updates;

namespace Quibbon.Tests;

/// <summary>What the LLM of the hub does for each client is counted, and ends at the amount of this client.</summary>
public class ClientAiTests
{
    private static readonly LlmRequest Request = new("system", new string('x', 300), new JsonObject());

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private Hub _hub = null!;
    private ClientBook _clients = null!;
    private ClientUse _use = null!;
    private AiKeys _keys = null!;
    private AnthropicReceiver _anthropic = null!;
    private Client _miller = null!, _jones = null!;

    [SetUp]
    public void SetUp()
    {
        (_folder, _clock.Now) = (new TempFolder(), new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero));
        (_hub, _clients, _use) = (new Hub(In("servers.json"), null, _clock), new ClientBook(In("clients.json"), _clock), OpenUse());
        _anthropic = new AnthropicReceiver();
        _keys = OpenKeys();
        (_miller, _jones) = (_clients.Add("Miller"), _clients.Add("Jones"));
        foreach (var name in new[] { "bikes", "law", "ours" })
        {
            using var key = Identity.LoadOrCreate(In($"{name}.pem"));
            Assert.That(_hub.Add(name, key.Id), Is.Null);
        }

        Assert.That((_hub.SetClient("bikes", _miller), _hub.SetClient("law", _jones)), Is.EqualTo((true, true)));
    }

    [TearDown]
    public void TearDown()
    {
        _keys.Dispose();
        _anthropic.Dispose();
        _folder.Dispose();
    }

    private string In(string file) => Path.Combine(_folder.Path, file);

    private AiKeys OpenKeys() => new(In("client-ai-keys.json"), "claude-x", 60, new HttpClient(_anthropic, disposeHandler: false), _clock);

    private ClientUse OpenUse() => new(In("client-use.json"), _clock);

    private sealed class Model(Func<CancellationToken, Task<LlmAnswer>> answer) : ILanguageModel
    {
        private int _asked;
        public int Asked => _asked;
        public string Owner { get; private set; } = "";

        public Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref _asked);
            Owner = request.Owner;
            return answer(cancellation);
        }
    }

    private static Model Uses(long input, long output) => new(_ => Task.FromResult(new LlmAnswer("ok", new TokenUse(input, output))));

    private ILanguageModel For(string server, ILanguageModel model, int atOnce = 1) =>
        new ClientAi(_hub, _clients, _use, _keys, new AiCounting(), () => model, new SemaphoreSlim(atOnce), NullLogger<ClientAi>.Instance).For(_hub.Find(server)!);

    private long Counted(Client client) => _use.Of(client.Id).Counted;

    private void Limit(Client client, long? amount) => _clients.SetLimits(client.Id, null, amount);

    [TestCase(1000, 100, 0, 0, 0, ExpectedResult = 1500)]
    [TestCase(10_000, 100, 8000, 1000, 500, ExpectedResult = 500 + 800 + 1250 + 1000 + 500)]
    [TestCase(100_000, 0, 0, 0, 0, ExpectedResult = 100_000)]
    [TestCase(100_001, 10, 100_000, 0, 0, ExpectedResult = (1 + 10_000 + 50) * 5)]
    [TestCase(1, 0, 1, 0, 0, ExpectedResult = 1)]
    public long Each_kind_of_token_counts_what_it_costs(long input, long output, long read, long written, long writtenLong) =>
        new AiCounting().Count(new TokenUse(input, output) { CacheRead = read, CacheWritten = written, CacheWrittenLong = writtenLong });

    [Test]
    public async Task Each_client_has_an_amount_of_its_own_and_the_team_has_none()
    {
        Limit(_miller, 1000);
        Limit(_jones, 1000);
        var model = Uses(1000, 0);
        await For("bikes", model).AnswerAsync(Request, default);
        var refused = Assert.ThrowsAsync<NoAiException>(() => For("bikes", model).AnswerAsync(Request, default))!;
        Assert.That(refused.Message, Is.EqualTo("The AI of this month is used up. It is back on 1 January 2027 (UTC)."));
        Assert.That((Counted(_miller), Counted(_jones), model.Asked), Is.EqualTo((1000L, 0L, 1)));

        await For("law", model).AnswerAsync(Request, default);
        for (var i = 0; i < 3; i++) await For("ours", model).AnswerAsync(Request, default);
        Assert.That((Counted(_miller), Counted(_jones), model.Asked), Is.EqualTo((1000L, 1000L, 5)));
    }

    [Test]
    public async Task No_limit_is_counted_too_and_zero_means_none()
    {
        var model = Uses(5000, 100);
        await For("bikes", model).AnswerAsync(Request, default);
        Assert.That(_use.Of(_miller.Id), Is.EqualTo(new MonthOfUse("2026-12", 5500, 0, 1, false, new DateOnly(2027, 1, 1))));
        Limit(_miller, 0);
        Assert.That(() => For("bikes", model).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>().With.Message.EqualTo("The hub gives no AI to this server."));
        Assert.That((model.Asked, _use.Of(_miller.Id).PercentOf(0)), Is.EqualTo((1, 100)));
        // Granting works from there too.
        _clients.Grant(_miller.Id, "2026-12", 6000);
        await For("bikes", model).AnswerAsync(Request, default);
        Assert.That(model.Asked, Is.EqualTo(2));
    }

    /// <summary>A server that moves on neither takes its use along, nor what the other client has left.</summary>
    [Test]
    public async Task The_use_stays_with_the_client_when_a_server_goes()
    {
        var model = Uses(700, 0);
        var bikes = For("bikes", model);
        await bikes.AnswerAsync(Request, default);
        _hub.SetClient("bikes", null);
        await bikes.AnswerAsync(Request, default);
        _hub.SetClient("bikes", _jones);
        await bikes.AnswerAsync(Request, default);
        Assert.That((Counted(_miller), Counted(_jones)), Is.EqualTo((700L, 700L)));

        // And a server that was removed, whose name another one has now, asks for nobody.
        _hub.Remove("bikes");
        using var key = Identity.LoadOrCreate(In("other.pem"));
        _hub.Add("bikes", key.Id);
        _hub.SetClient("bikes", _miller);
        Assert.That(() => bikes.AnswerAsync(Request, default), Throws.TypeOf<NoAiException>());
        Assert.That(Counted(_miller), Is.EqualTo(700));
    }

    [Test]
    public void A_server_of_a_client_that_nobody_knows_gets_nothing()
    {
        _clients.Remove(_miller.Id);
        var model = Uses(1, 1);
        Assert.That(() => For("bikes", model).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>());
        Assert.That(model.Asked, Is.Zero);
    }

    /// <summary>Each question holds its place from the moment it leaves, so only those that still fit leave.</summary>
    [Test]
    public async Task Questions_at_the_same_time_cannot_run_far_past_the_end()
    {
        var go = new TaskCompletionSource<LlmAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model(_ => go.Task);
        // An estimate is a little over 10,000: 2,000 tokens of an answer, and the question.
        Limit(_miller, 25_000);
        var bikes = For("bikes", model, atOnce: 50);
        var all = Enumerable.Range(0, 50).Select(_ => Task.Run(() => bikes.AnswerAsync(Request, default))).ToList();
        for (var i = 0; i < 1000 && all.Count(t => t.IsCompleted) < 47; i++) await Task.Delay(5);
        await Task.Delay(100);
        Assert.That((model.Asked, all.Count(t => t.IsFaulted)), Is.EqualTo((3, 47)));
        Assert.That(_use.Of(_miller.Id).Begun, Is.EqualTo(Counted(_miller)).And.GreaterThan(25_000));

        // They used less than was held for them, so there is room again.
        go.SetResult(new LlmAnswer("ok", new TokenUse(100, 0)));
        await Task.WhenAll(all.Where(t => !t.IsFaulted));
        Assert.That(_use.Of(_miller.Id) with { Answers = 0 }, Is.EqualTo(new MonthOfUse("2026-12", 300, 0, 0, false, new DateOnly(2027, 1, 1))));
        await bikes.AnswerAsync(Request, default);
        Assert.That(Counted(_miller), Is.EqualTo(400));
    }

    [Test]
    public async Task A_hub_that_ends_in_the_middle_of_a_question_has_counted_it()
    {
        await For("bikes", Uses(1000, 0)).AnswerAsync(Request, default);
        var never = new TaskCompletionSource<LlmAnswer>();
        var running = For("bikes", new Model(_ => never.Task)).AnswerAsync(Request, default);
        var held = _use.Of(_miller.Id).Begun;
        Assert.That((running.IsCompleted, held), Is.EqualTo((false, new AiCounting().Count(new TokenUse(103, 2000) { CacheWritten = 103 }))));

        // Nothing ended here, as after a power failure. The file is all that is left.
        _use = OpenUse();
        Assert.That(_use.Of(_miller.Id), Is.EqualTo(new MonthOfUse("2026-12", 1000 + held, 0, 2, true, new DateOnly(2027, 1, 1))));
        // It counts once, and not again with each start.
        _use.Settle(_use.Take(_miller, 5)!, 0, false);
        Assert.That(OpenUse().Of(_miller.Id).Counted, Is.EqualTo(1000 + held));
    }

    private static readonly long Estimated = new AiCounting().Count(new TokenUse(103, 2000) { CacheWritten = 103 });

    private static IEnumerable<TestCaseData> Failures()
    {
        yield return new TestCaseData(new LlmException("cut off") { Use = new TokenUse(100, 20) }, 200L, false).SetName("A failure says what it used");
        yield return new TestCaseData(new LlmException("no answer in time"), Estimated, true).SetName("A failure says nothing");
        yield return new TestCaseData(new LlmException("wrong key") { IsFree = true }, 0L, false).SetName("The question was refused");
        yield return new TestCaseData(new OperationCanceledException(), Estimated, true).SetName("The hub stops");
        yield return new TestCaseData(new InvalidOperationException("a mistake"), Estimated, true).SetName("Something unexpected");
    }

    [TestCaseSource(nameof(Failures))]
    public void A_question_that_failed_counts_unless_the_model_never_saw_it(Exception failure, long counted, bool isEstimated)
    {
        Assert.CatchAsync(() => For("bikes", new Model(_ => throw failure)).AnswerAsync(Request, default));
        Assert.That(_use.Of(_miller.Id), Is.EqualTo(new MonthOfUse("2026-12", counted, 0, counted > 0 ? 1 : 0, isEstimated, new DateOnly(2027, 1, 1))));
    }

    [Test]
    public async Task An_answer_without_its_use_is_estimated_and_marked()
    {
        await For("bikes", new Model(_ => Task.FromResult(new LlmAnswer(new string('a', 300))))).AnswerAsync(Request, default);
        Assert.That(_use.Of(_miller.Id), Is.EqualTo(new MonthOfUse("2026-12", 103 + 101 * 5, 0, 1, true, new DateOnly(2027, 1, 1))));
    }

    [Test]
    public async Task A_month_begins_at_midnight_UTC_and_a_question_counts_for_the_month_it_was_asked_in()
    {
        Limit(_miller, 1000);
        _clients.Grant(_miller.Id, "2026-12", 500);
        _clock.Now = new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero);
        var late = new TaskCompletionSource<LlmAnswer>();
        var running = For("bikes", new Model(_ => late.Task)).AnswerAsync(Request, default);
        Assert.That(() => For("bikes", Uses(1, 0)).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>());

        // The same moment in a time zone further east changes nothing.
        _clock.Now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.FromHours(9));
        Assert.That(_use.Of(_miller.Id), Is.EqualTo(new MonthOfUse("2027-01", 0, 0, 0, false, new DateOnly(2027, 2, 1))));
        late.SetResult(new LlmAnswer("ok", new TokenUse(1400, 0)));
        await running;
        Assert.That(Counted(_miller), Is.Zero);
        await For("bikes", Uses(1000, 0)).AnswerAsync(Request, default);
        Assert.That(() => For("bikes", Uses(1, 0)).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>().With.Message.Contains("1 February 2027"), "what was granted in December is over");
        _clock.Now = new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero);
        Assert.That(Counted(_miller), Is.EqualTo(1400), "a clock that goes back finds the old month");
    }

    /// <summary>When it cannot be written down, it cannot be counted, so it does not happen.</summary>
    [Test]
    public void Nothing_is_asked_when_it_cannot_be_written_down()
    {
        Directory.CreateDirectory(In("client-use.json.tmp"));
        var model = Uses(1, 1);
        Assert.That(() => For("bikes", model).AnswerAsync(Request, default), Throws.InstanceOf<UnauthorizedAccessException>().Or.InstanceOf<IOException>());
        Assert.That((model.Asked, Counted(_miller)), Is.EqualTo((0, 0L)));
    }

    [Test]
    public void A_file_that_cannot_be_read_is_told()
    {
        File.WriteAllText(In("client-use.json"), "{");
        Assert.That((OpenUse().IsLost, File.Exists(In("client-use.json.unreadable")), OpenUse().IsLost), Is.EqualTo((true, true, false)));
    }

    private sealed class Announcer : IAnnouncer
    {
        public List<string> Texts { get; } = [];
        public void Announce(string text, bool quiet = false) => Texts.Add(text);
    }

    [Test]
    public void The_team_hears_once_at_80_percent_and_once_at_the_end()
    {
        var team = new Announcer();
        void Look() => new ClientCare(_clients, _use, _keys, new Told(In("told.json")), [team], null, _clock, NullLogger<ClientCare>.Instance).Look();
        void Add(long sum) => _use.Settle(_use.Take(_clients.Find(_miller.Id)!, 1)!, sum, false);
        Add(500);
        Limit(_miller, 1000);
        Add(299);
        // What is only held for a question that runs is no news yet.
        var running = _use.Take(_clients.Find(_miller.Id)!, 900)!;
        Look();
        Assert.That(team.Texts, Is.Empty);
        _use.Settle(running, 1, false);
        Look();
        Look();
        Assert.That(team.Texts, Has.Count.EqualTo(1).And.One.Contains("The client Miller has used 80% of its AI for this month, which lasts until 1 January 2027 (UTC)."));
        Add(300);
        Look();
        Look();
        Assert.That(team.Texts, Has.Count.EqualTo(2).And.One.Contains("has used all of its AI for this month"));

        _clients.Grant(_miller.Id, "2026-12", 1000);
        Look();
        Assert.That(team.Texts, Has.Count.EqualTo(2));
        _clock.Now = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Look();
        Add(900);
        Look();
        Assert.That(team.Texts, Has.Count.EqualTo(3).And.Some.Contains("90%"));
        Limit(_jones, 0);
        Look();
        Assert.That(team.Texts, Has.Count.EqualTo(3), "nobody hears of a client that was never to have AI");
    }

    /// <summary>What the model servers say about caches. The numbers of Anthropic do not overlap, and its total for writing is split by how long it lasts.</summary>
    [Test]
    public async Task The_use_is_read_with_its_caches()
    {
        const string Answer = """{"content":[{"type":"text","text":"{}"}],"stop_reason":"end_turn","usage":{"input_tokens":50,"cache_read_input_tokens":1800,"cache_creation_input_tokens":248,"cache_creation":{"ephemeral_5m_input_tokens":148,"ephemeral_1h_input_tokens":100},"output_tokens":503}}""";
        async Task<LlmAnswer> AskAsync(string answer, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var http = new HttpClient(new Says(answer, status));
            return await new ClaudeModel(http, new LlmSettings { Model = "m", ApiKey = "k" }).AnswerAsync(Request, default);
        }

        Assert.That((await AskAsync(Answer)).Use, Is.EqualTo(new TokenUse(2098, 503) { CacheRead = 1800, CacheWritten = 148, CacheWrittenLong = 100 }));
        Assert.That(Assert.ThrowsAsync<LlmException>(() => AskAsync(Answer.Replace("end_turn", "max_tokens", StringComparison.Ordinal)))!.Use?.Output, Is.EqualTo(503), "an answer that was cut off is paid for too");
        Assert.That(Assert.ThrowsAsync<LlmException>(() => AskAsync("{}", HttpStatusCode.Unauthorized))!.IsFree, Is.True);
        Assert.That(Assert.ThrowsAsync<LlmException>(() => AskAsync("{}", HttpStatusCode.InternalServerError))!.IsFree, Is.False);
    }

    private sealed class Says(string answer, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") });
    }

    /// <summary>The hub looks at the websites of its servers itself. What its AI does about one of a client counts for the client.</summary>
    [Test]
    public async Task An_investigation_of_the_hub_about_the_server_of_a_client_counts_too()
    {
        var model = Uses(1000, 0);
        var ai = new ClientAi(_hub, _clients, _use, _keys, new AiCounting(), () => model, new SemaphoreSlim(1), NullLogger<ClientAi>.Instance);
        var ofTeam = new Model(_ => throw new LlmException("the usual model of the hub"));
        var store = new IncidentStore(In("fleet.json"));
        var desk = FleetLead.CreateDesk(_hub, store, ofTeam, new LlmSettings { MaxSteps = 2 }, [], _clock, modelFor: i => ai.ForProblem(OutsideWatch.ServerOf(i.RuleKey)));
        foreach (var (id, key) in new (string, string?)[] { ("i1", "website-down:bikes/shop"), ("i2", "website-down:ours/shop"), ("i3", null) })
        {
            store.Add(new Incident(id, key, "x", _clock.Now, "b"));
            await desk.InvestigateAsync(id, default);
        }

        Assert.That((model.Asked, ofTeam.Asked, Counted(_miller), Counted(_jones)), Is.EqualTo((2, 2, 2000L, 0L)));
    }

    private Task<AiKeyInfo> KeepAsync(Client client, string key) => _keys.SetAsync(client.Id, key, () => true, default);

    [Test]
    public async Task A_client_with_a_key_uses_it_for_its_own_servers_and_its_amount_does_not_count()
    {
        Limit(_miller, 0);
        await KeepAsync(_miller, AnthropicReceiver.Key('a'));
        await KeepAsync(_jones, AnthropicReceiver.Key('b'));
        _anthropic.Asked.Clear();
        var ofHub = Uses(100, 0);
        // The hub is busy, and nobody with a key waits for it.
        foreach (var server in new[] { "bikes", "law" }) Assert.That((await For(server, ofHub, atOnce: 0).AnswerAsync(Request, default)).Text, Is.EqualTo("{}"));
        await For("ours", ofHub).AnswerAsync(Request, default);
        Assert.That(_anthropic.Asked.Select(a => (a.Address, a.Key)), Is.EqualTo(new[] { ("https://api.anthropic.com/v1/messages", AnthropicReceiver.Key('a')), ("https://api.anthropic.com/v1/messages", AnthropicReceiver.Key('b')) }));
        Assert.That((ofHub.Asked, Counted(_miller), Counted(_jones)), Is.EqualTo((1, 0L, 0L)));

        // It is about the server now: the key does not go with it, and neither does it stay when it is removed.
        var bikes = For("bikes", ofHub);
        _hub.SetClient("bikes", null);
        await bikes.AnswerAsync(Request, default);
        _hub.SetClient("bikes", _miller);
        Assert.That((_keys.Remove(_miller.Id), _keys.Remove(_miller.Id)), Is.EqualTo((true, false)));
        Assert.That(() => bikes.AnswerAsync(Request, default), Throws.TypeOf<NoAiException>().With.Message.EqualTo("The hub gives no AI to this server."));
        Assert.That((_anthropic.Asked.Count, ofHub.Asked), Is.EqualTo((2, 2)));
    }

    /// <summary>For the cache of the model server.</summary>
    [Test]
    public async Task Every_question_says_whose_it_is()
    {
        var model = Uses(1, 1);
        foreach (var (server, owner) in new[] { ("bikes", _miller.Id), ("law", _jones.Id), ("ours", "") })
        {
            await For(server, model).AnswerAsync(Request with { Owner = "somebody else" }, default);
            Assert.That(model.Owner, Is.EqualTo(owner));
        }
    }

    /// <summary>Also when the hub has none itself.</summary>
    [Test]
    public async Task A_key_works_on_a_hub_without_an_LLM()
    {
        await KeepAsync(_miller, AnthropicReceiver.Key('a'));
        var ai = new ClientAi(_hub, _clients, _use, _keys, new AiCounting(), null, new SemaphoreSlim(1), NullLogger<ClientAi>.Instance);
        Assert.That((await ai.For(_hub.Find("bikes")!).AnswerAsync(Request, default)).Text, Is.EqualTo("{}"));
        Assert.That(() => ai.For(_hub.Find("law")!).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>().With.Message.StartsWith("The hub has no LLM."));
        Assert.That((ai.DescriptionFor(_hub.Find("bikes")!, "ofHub"), ai.DescriptionFor(_hub.Find("law")!, "ofHub")), Is.EqualTo(("claude · claude-x, with the key of the client", "ofHub")));
    }

    [Test]
    public async Task A_key_that_fails_says_so_and_the_hub_does_not_help_out()
    {
        await KeepAsync(_miller, AnthropicReceiver.Key('a'));
        var ofHub = Uses(100, 0);
        var team = new Announcer();
        void Look() => new ClientCare(_clients, _use, _keys, new Told(In("told.json")), [team], null, _clock, NullLogger<ClientCare>.Instance).Look();
        // Even when the answer repeats the key.
        (_anthropic.Status, _anthropic.Answer) = (HttpStatusCode.Unauthorized, $$"""{"error":{"message":"invalid x-api-key {{AnthropicReceiver.Key('a')}}" } }""");
        var refused = Assert.ThrowsAsync<NoAiException>(() => For("bikes", ofHub).AnswerAsync(Request, default))!;
        Assert.That(refused.Message, Is.EqualTo("The client's own AI key did not work, and the AI of the hub is not used instead. The Claude API answered with status 401: invalid x-api-key (the key)"));
        Assert.That((ofHub.Asked, _keys.Of(_miller.Id)!.Problem), Is.EqualTo((0, "The Claude API answered with status 401: invalid x-api-key (the key)")));
        Look();
        Look();
        Assert.That(team.Texts, Has.Count.EqualTo(1).And.One.Contains("The AI key of the client Miller does not work"));

        // Too much at once says nothing about the key.
        (_anthropic.Status, _anthropic.Answer) = (HttpStatusCode.OK, AnthropicReceiver.Good);
        await For("bikes", ofHub).AnswerAsync(Request, default);
        _anthropic.Status = HttpStatusCode.TooManyRequests;
        Assert.That(() => For("bikes", ofHub).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>());
        _anthropic.Failure = new HttpRequestException("10.0.0.7:3128 refused");
        Assert.That(() => For("bikes", ofHub).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>().With.Message.EndsWith("instead. Anthropic cannot be reached."));
        Assert.That((ofHub.Asked, _keys.Of(_miller.Id)!.Problem), Is.EqualTo((0, "")));
    }

    [Test]
    public async Task Only_a_key_that_works_is_kept()
    {
        foreach (var text in new[] { "", "sk-ant-api", "sk-ant-oat01-" + new string('a', 40), "sk-ant-admin01-" + new string('a', 40), "sk-" + new string('a', 40), AnthropicReceiver.Key('a') + "\r\nHost: x", AnthropicReceiver.Key('a') + "é", "https://example.com" })
            Assert.That(() => KeepAsync(_miller, text), Throws.TypeOf<RejectedException>().With.Message.StartsWith("That is not an API key"), text);
        Assert.That(_anthropic.Asked, Is.Empty, "nothing leaves that is no key");

        Assert.That((await KeepAsync(_miller, $" {AnthropicReceiver.Key('a')}\n")).LastFour, Is.EqualTo("aaaa"));
        Assert.That((await KeepAsync(_miller, AnthropicReceiver.Key('b'))).LastFour, Is.EqualTo("bbbb"));
        (_anthropic.Status, _anthropic.Answer) = (HttpStatusCode.Unauthorized, """{"error":{"message":"invalid x-api-key"}}""");
        Assert.That(() => KeepAsync(_miller, AnthropicReceiver.Key('c')), Throws.TypeOf<RejectedException>().With.Message.EndsWith("The Claude API answered with status 401: invalid x-api-key"));
        _anthropic.Status = HttpStatusCode.OK;
        Assert.That(() => _keys.SetAsync(_miller.Id, AnthropicReceiver.Key('c'), () => false, default), Throws.TypeOf<RejectedException>());
        Assert.That(_keys.Of(_miller.Id)!.LastFour, Is.EqualTo("bbbb"), "the one from before stays");

        using var again = OpenKeys();
        Assert.That((again.Of(_miller.Id)!.LastFour, again.Of(_miller.Id)!.Problem, again.Of(_jones.Id)), Is.EqualTo(("bbbb", (string?)null, (AiKeyInfo?)null)));
        if (!OperatingSystem.IsWindows()) Assert.That(File.GetUnixFileMode(In("client-ai-keys.json")), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
    }

    /// <summary>It would take the key along to wherever the answer points.</summary>
    [Test]
    public async Task A_key_never_follows_a_redirect()
    {
        using var listener = new HttpListener();
        var port = LinkTests.FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var first = listener.GetContextAsync();
        using var http = AiKeys.CreateClient();
        var answer = http.GetAsync($"http://127.0.0.1:{port}/a");
        var context = await first;
        context.Response.Redirect($"http://127.0.0.1:{port}/b");
        context.Response.Close();
        // What would answer there.
        _ = listener.GetContextAsync().ContinueWith(t => t.Result.Response.Close(), TaskContinuationOptions.OnlyOnRanToCompletion);
        Assert.That((await answer.WaitAsync(TimeSpan.FromSeconds(20))).StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
    }

    /// <summary>What counts is whose the server is when the question leaves, and not when it began to wait.</summary>
    [Test]
    public async Task A_server_that_moves_while_it_waits_counts_for_its_new_client()
    {
        var (model, turn) = (Uses(500, 0), new SemaphoreSlim(0));
        var waiting = new ClientAi(_hub, _clients, _use, _keys, new AiCounting(), () => model, turn, NullLogger<ClientAi>.Instance).For(_hub.Find("bikes")!).AnswerAsync(Request, default);
        _hub.SetClient("bikes", null);
        _hub.SetClient("bikes", _jones);
        turn.Release();
        await waiting;
        Assert.That((model.Owner, Counted(_miller), Counted(_jones)), Is.EqualTo((_jones.Id, 0L, 500L)));
    }

    [Test]
    public async Task After_the_last_day_the_hub_gives_no_AI_and_a_new_day_brings_it_back()
    {
        await KeepAsync(_jones, AnthropicReceiver.Key('b'));
        foreach (var client in new[] { _miller, _jones }) _clients.SetLimits(client.Id, null, null, new DateOnly(2026, 12, 31));
        var model = Uses(1, 1);
        // The last second of the last day, in UTC.
        _clock.Now = new DateTimeOffset(2027, 1, 1, 0, 59, 59, TimeSpan.FromHours(1));
        foreach (var server in new[] { "bikes", "law", "ours" }) await For(server, model).AnswerAsync(Request, default);
        _clock.Now = _clock.Now.AddSeconds(1);
        _anthropic.Asked.Clear();
        foreach (var server in new[] { "bikes", "law" })
            Assert.That(() => For(server, model).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>().With.Message.EqualTo("The access of this client has ended, so the hub gives its servers no AI."), server);
        await For("ours", model).AnswerAsync(Request, default);
        Assert.That((model.Asked, _anthropic.Asked.Count), Is.EqualTo((3, 0)), "also not with the key of the client");

        _clients.SetLimits(_miller.Id, null, null, new DateOnly(2027, 1, 1));
        await For("bikes", model).AnswerAsync(Request, default);
        Assert.That(() => For("law", model).AnswerAsync(Request, default), Throws.TypeOf<NoAiException>());
    }

    [Test]
    public void The_team_hears_7_days_and_1_day_before_the_end()
    {
        var team = new Announcer();
        void LookOn(int month, int day)
        {
            _clock.Now = new DateTimeOffset(2027, month, day, 12, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 2; i++) new ClientCare(_clients, _use, _keys, new Told(In("told.json")), [team], null, _clock, NullLogger<ClientCare>.Instance).Look();
        }

        _clients.SetLimits(_miller.Id, null, null, new DateOnly(2027, 3, 20));
        LookOn(3, 12);
        Assert.That(team.Texts, Is.Empty);
        for (var day = 13; day < 19; day++) LookOn(3, day);
        Assert.That(team.Texts, Has.Count.EqualTo(1).And.One.Contains("The access of the client Miller lasts until 20 March 2027 (UTC), 7 more days."));
        for (var day = 19; day < 31; day++) LookOn(3, day);
        Assert.That(team.Texts, Has.Count.EqualTo(2).And.One.Contains("which is tomorrow"));

        // Another day is news again, and a hub that was off tells it late, once.
        _clients.SetLimits(_miller.Id, null, null, new DateOnly(2027, 4, 10));
        LookOn(4, 1);
        LookOn(4, 10);
        LookOn(4, 11);
        Assert.That(team.Texts, Has.Count.EqualTo(3).And.One.Contains("which is today"));
    }

    /// <summary>
    /// Whatever gets an LLM is named here. Whoever adds something thinks first about whether it may work for the server of a client, because then it has to
    /// go through <see cref="ClientAi"/>.
    /// </summary>
    [Test]
    public void Nothing_else_gets_an_LLM()
    {
        const BindingFlags Every = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        // A server only asks the hub through HubModel.
        static bool HasModel(Type type) => type != typeof(HubModel) && typeof(ILanguageModel).IsAssignableFrom(type) || type.IsGenericType && type.GetGenericArguments().Any(HasModel);
        var found = new[] { typeof(ClientAi).Assembly, typeof(ILanguageModel).Assembly }.SelectMany(a => a.GetTypes())
            .Where(t => !typeof(ILanguageModel).IsAssignableFrom(t) && t.Name[0] != '<' && t.DeclaringType?.Name.StartsWith('<') != true && t.Name != "Program")
            .Where(t => t.GetConstructors(Every).Any(c => c.GetParameters().Any(p => HasModel(p.ParameterType))) || t.GetMethods(Every).Any(m => m.Name[0] != '<' && (HasModel(m.ReturnType) || m.GetParameters().Any(p => HasModel(p.ParameterType)))))
            .Select(t => t.DeclaringType is { } outer ? $"{outer.Name}.{t.Name}" : t.Name);
        Assert.That(found.Order(), Is.EqualTo(new[]
        {
            // The keys of clients, for ClientAi only.
            nameof(AiKeys), "AiKeys.Entry",
            // Counts it.
            nameof(ClientAi),
            // For the hub itself. What is about one server of a client comes from ClientAi.
            nameof(FleetLead),
            // For the server it runs on, and for the hub.
            nameof(IncidentDesk),
            // Asks ClientAi.
            "SharedLlm.Guest",
        }.Order()));
        Assert.That(typeof(SharedLlm).GetConstructors().Single().GetParameters().Select(p => p.ParameterType), Has.Member(typeof(ClientAi)));
    }
}
