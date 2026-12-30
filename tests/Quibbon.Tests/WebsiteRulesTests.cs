using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Incidents;
using Quibbon.Llm;
using Quibbon.Metrics;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Rules;

namespace Quibbon.Tests;

/// <summary>Websites that are down: what the rules say, and when the LLM is asked.</summary>
public class WebsiteRulesTests
{
    private const string Key = "website-down:shop";
    private const string Answer = """{"step":"diagnosis","check":"none","summary":"The database is slow.","cause":"A big report.","severity":"high","actions":[]}""";
    private const string Timeout = "No answer within 15 seconds.";

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private IncidentStore _store = null!;
    private Memory _memory = null!;
    private FakeNotifier _notifier = null!;
    private ScriptedModel _model = null!;
    private RulesFirst _switch = null!;
    private Settings _settings = null!;
    private RuleEngine _rules = null!;
    private IncidentDesk _desk = null!;

    [SetUp]
    public void SetUp()
    {
        (_folder, _clock.Now) = (new TempFolder(), new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        Start(Answer, Answer, Answer);
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private void Start(params string[] answers)
    {
        _settings = new Settings { Monitor = { Services = ["nginx"], Websites = [new WebsiteSettings { Name = "shop", Url = "https://shop.example/", Service = "nginx" }] } };
        _settings.Harness.DryRun = false;
        _store = new IncidentStore(Path.Combine(_folder.Path, "incidents.json"));
        _memory = new Memory(new JsonMemoryStore(Path.Combine(_folder.Path, "memory.json"), new MemorySettings()), new MemorySettings());
        (_notifier, _model, _rules) = (new FakeNotifier(), new ScriptedModel(answers) { Use = new TokenUse(10, 5) }, new RuleEngine(_settings.Monitor));
        _switch = new RulesFirst(Path.Combine(_folder.Path, "rules-first.json"));
        var harness = new Harness([new RestartServiceAction(_settings, new FakeServices())], _settings.Harness, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock);
        _desk = new IncidentDesk(_store, new ProbeCatalog([.. Enumerable.Range(0, 20).Select(i => new FakeProbe($"look{i}", $"fine {i}"))]), new FirstChecks(new Settings()), harness, _model, _settings.Llm, [_notifier], _clock, memory: _memory, tokens: new TokenBook(Path.Combine(_folder.Path, "tokens.json"), _clock), rulesFirst: _switch);
    }

    /// <summary>One round each half minute, and whatever is due is worked on, as the services do.</summary>
    private async Task RunAsync(double minutes, bool up = false, string error = Timeout, WebsiteFailure failure = default, bool? isElsewhere = null, ServiceState nginx = ServiceState.Running)
    {
        for (var i = 0; i < minutes * 2; i++)
        {
            _clock.Now += TimeSpan.FromSeconds(30);
            var site = new WebsiteStatus("shop", "https://shop.example/", up, up ? 200 : null, 9, up ? null : error) { Failure = failure, IsElsewhere = isElsewhere };
            _desk.Apply(_rules.Evaluate(new Snapshot(_clock.Now, new MachineMetrics(0, 100, 90, [], 0, 0), [new ServiceStatus("nginx", nginx)], [site])), _rules);
            foreach (var due in _store.All.Where(w => w is { RuleKey: Key, State: IncidentState.Queued }).ToList()) await _desk.InvestigateAsync(due.Id, default);
        }
    }

    private Incident Last => _store.All.First(i => i.RuleKey == Key);

    [Test]
    public async Task A_short_outage_needs_no_AI()
    {
        await RunAsync(3);
        Assert.That((Last.State, Last.IdentifiedBy, Last.MayEndSoon), Is.EqualTo((IncidentState.NeedsYou, IdentifiedBy.Nobody, true)));
        Assert.That(_notifier.Sent.Select(s => s.Headline), Is.EqualTo(new[] { "New problem" }), "as early as ever");
        await RunAsync(1, up: true);
        Assert.That((Last.State, Last.IdentifiedBy, Last.AskAiAt), Is.EqualTo((IncidentState.Resolved, IdentifiedBy.Rules, (DateTimeOffset?)null)));
        Assert.That(Last.Diagnosis!.Summary, Is.EqualTo("The website works again, 2 minutes after this problem was opened. It is the first time in 7 days. The AI was not asked."));
        for (var i = 0; i < 4; i++)
        {
            await RunAsync(3);
            await RunAsync(1, up: true);
        }

        Assert.That(Last.Diagnosis!.Summary, Does.Contain("It is the 5th time in 7 days."));
        Assert.That(Last.Diagnosis.Steps.Single().Text, Does.Contain("downMinutes"));
        Assert.That(_model.Requests, Is.Empty);
    }

    [Test]
    public async Task After_five_minutes_the_AI_looks_and_its_answer_is_used_again()
    {
        await RunAsync(5);
        Assert.That(_model.Requests, Is.Empty);
        await RunAsync(3);
        Assert.That((_model.Requests.Count, Last.IdentifiedBy, Last.Diagnosis!.Summary), Is.EqualTo((1, IdentifiedBy.Ai, "The database is slow.")));
        await RunAsync(40);
        Assert.That(_model.Requests, Has.Count.EqualTo(1), "once");
        await RunAsync(1, up: true);

        // The same again: the earlier answer at once, and the AI only when it lasts.
        await RunAsync(3);
        Assert.That((_model.Requests.Count, Last.IdentifiedBy, Last.Diagnosis!.Cause), Is.EqualTo((1, IdentifiedBy.Rules, "A big report.")));
        Assert.That(Last.Diagnosis.Summary, Does.StartWith("The same outage was here before. On 2026-12-23, the AI said: The database is slow.").And.Contain("2nd time"));
        await RunAsync(1, up: true);
        await RunAsync(29);
        Assert.That(_model.Requests, Has.Count.EqualTo(1));
        await RunAsync(4);
        Assert.That((_model.Requests.Count, Last.IdentifiedBy), Is.EqualTo((2, IdentifiedBy.Ai)));
        await RunAsync(1, up: true);

        // Another error, or a week later, is a new question.
        await RunAsync(3, error: "Connection refused");
        Assert.That(Last.Diagnosis, Is.Null);
        await RunAsync(1, up: true);
        _clock.Now += TimeSpan.FromDays(8);
        await RunAsync(3);
        Assert.That(Last.Diagnosis, Is.Null);
    }

    [Test]
    public async Task What_a_short_outage_says_does_not_replace_the_cause_that_the_AI_found()
    {
        await RunAsync(8);
        await RunAsync(1, up: true);
        await RunAsync(3, error: "Connection refused");
        await RunAsync(1, up: true);
        Assert.That(_memory.Lessons.Single().Cause, Is.EqualTo("A big report."));
    }

    [Test]
    public async Task Plain_causes_are_explained_without_the_AI()
    {
        await RunAsync(60, isElsewhere: true);
        Assert.That((Last.State, Last.IdentifiedBy), Is.EqualTo((IncidentState.NeedsYou, IdentifiedBy.Rules)));
        Assert.That(Last.Diagnosis!.Summary, Does.StartWith("This website is hosted elsewhere, so nothing on the server that watches it can fix it."));
        Assert.That(_notifier.Sent.Select(s => s.Headline), Is.EqualTo(new[] { "New problem" }).Or.EqualTo(new[] { "New problem", "Diagnosis" }));
        await RunAsync(1, up: true);
        await RunAsync(10, failure: WebsiteFailure.NameNotFound);
        Assert.That(Last.Diagnosis!.Summary, Does.StartWith("The name shop.example cannot be found"));
        await RunAsync(1, up: true);
        await RunAsync(10, failure: WebsiteFailure.CertificateExpired, isElsewhere: true);
        Assert.That(Last.Diagnosis!.Summary, Does.StartWith("This website is hosted elsewhere").And.Contain("certificate of shop.example is not valid today"));
        Assert.That(_model.Requests, Is.Empty);

        // A person can always ask.
        Assert.That(_desk.Say(Last.Id, "Are you sure?"));
        await _desk.InvestigateAsync(Last.Id, default);
        Assert.That((_model.Requests.Count, Last.IdentifiedBy), Is.EqualTo((1, IdentifiedBy.Ai)));
    }

    [Test]
    public async Task When_the_service_runs_again_but_the_website_does_not_the_AI_looks_after_all()
    {
        await RunAsync(3, nginx: ServiceState.Stopped);
        Assert.That(Last.Diagnosis!.Summary, Does.Contain("nginx").And.Contain("does not run"));
        await RunAsync(4);
        Assert.That((Last.Diagnosis, Last.MayEndSoon, _model.Requests.Count), Is.EqualTo(((Diagnosis?)null, true, 0)));
        await RunAsync(3);
        Assert.That((Last.IdentifiedBy, _model.Requests.Count), Is.EqualTo((IdentifiedBy.Ai, 1)));

        // And the other way round: while it waits, the reason shows.
        await RunAsync(1, up: true);
        await RunAsync(2, error: "Connection refused");
        await RunAsync(1, error: "Connection refused", nginx: ServiceState.Stopped);
        Assert.That((Last.IdentifiedBy, Last.AskAiAt), Is.EqualTo((IdentifiedBy.Rules, (DateTimeOffset?)null)));
    }

    [Test]
    public async Task The_AI_gets_five_answers_and_a_person_gets_all_of_them()
    {
        Start([.. Enumerable.Range(0, 20).Select(i => $$"""{"step":"check","check":"look{{i}}","reason":"x"}""")]);
        await RunAsync(7);
        Assert.That(_model.Requests, Has.Count.EqualTo(5));
        Assert.That((Last.State, Last.Diagnosis), Is.EqualTo((IncidentState.NeedsYou, (Diagnosis?)null)), "it never comes to an end");
        Assert.That(_desk.Say(Last.Id, "Look again."));
        await _desk.InvestigateAsync(Last.Id, default);
        Assert.That(_model.Requests, Has.Count.EqualTo(5 + _settings.Llm.MaxSteps));
    }

    [Test]
    public async Task Where_an_action_may_run_alone_or_the_switch_is_off_the_AI_looks_at_once()
    {
        _settings.Harness.Modes["restart_service"] = "auto";
        await RunAsync(1.5);
        Assert.That(_model.Requests, Has.Count.EqualTo(1));

        await RunAsync(1, up: true);
        _settings.Harness.Modes.Clear();
        _switch.SwitchForWebsites(false);
        await RunAsync(1.5, isElsewhere: true);
        Assert.That(_model.Requests, Has.Count.EqualTo(2));
        var kept = new RulesFirst(Path.Combine(_folder.Path, "rules-first.json"));
        Assert.That((kept.IsOn, kept.IsOnForWebsites), Is.EqualTo((true, false)), "after a restart");
        File.WriteAllText(Path.Combine(_folder.Path, "old.json"), """{"isOn":false}""");
        var old = new RulesFirst(Path.Combine(_folder.Path, "old.json"));
        Assert.That((old.IsOn, old.IsOnForWebsites), Is.EqualTo((false, true)), "from version 0.52.0");
    }

    [Test]
    public async Task At_the_limit_it_waits_and_says_so_once()
    {
        _settings.Llm.MaxInvestigationsPerHour = 0;
        await RunAsync(30);
        Assert.That((Last.MayEndSoon, Last.Entries.Count(e => e.Text.StartsWith("Not investigated yet", StringComparison.Ordinal))), Is.EqualTo((true, 1)));
        _settings.Llm.MaxInvestigationsPerHour = 12;
        await RunAsync(6);
        Assert.That(Last.IdentifiedBy, Is.EqualTo(IdentifiedBy.Ai));
    }

    [Test]
    public async Task Ignored_while_it_waits_it_stays_ignored()
    {
        await RunAsync(3);
        Assert.That(_desk.Ignore(Last.Id, "Kim"));
        await RunAsync(20);
        Assert.That((_store.All.Count, Last.State, _model.Requests.Count), Is.EqualTo((1, IncidentState.Resolved, 0)));
    }

    private static bool? Judge(string site, string own) => SitePlaces.Judge([.. site.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(IPAddress.Parse)], [.. own.Split(' ').Select(IPAddress.Parse)]);

    [Test]
    public void Only_addresses_that_prove_it_say_that_a_website_is_elsewhere()
    {
        const string own = "203.0.113.5 10.0.0.4 127.0.0.1 2001:db9:1:2::1 fe80::1";
        Assert.That(Judge("198.51.100.7", own), Is.True);
        Assert.That(Judge("203.0.113.5", own), Is.False);
        Assert.That(Judge("::ffff:203.0.113.5", own), Is.False);
        Assert.That(Judge("198.51.100.7 203.0.113.5", own), Is.False, "one of several servers");
        Assert.That(Judge("2001:db9:1:2::99", own), Is.False, "its own network");
        Assert.That(Judge("2001:db9:7:2::99", own), Is.True);
        Assert.That(Judge("10.0.0.9", own), Is.Null, "a private address");
        Assert.That(Judge("104.16.1.1", own), Is.Null, "Cloudflare");
        Assert.That(Judge("198.51.100.7", "10.0.0.4 127.0.0.1"), Is.Null, "behind a router");
        Assert.That(Judge("198.51.100.7 2001:db9:7::1", "203.0.113.5"), Is.Null, "the server does not know its IPv6 address");
        Assert.That(Judge("", own), Is.Null);
    }

    [Test]
    public async Task The_place_is_remembered_when_DNS_fails()
    {
        var (asked, fails) = (0, false);
        var places = new SitePlaces(_clock, (_, _) => { asked++; return fails ? throw new SocketException((int)SocketError.TryAgain) : Task.FromResult<IPAddress[]>([IPAddress.Parse("198.51.100.7")]); }, () => [IPAddress.Parse("203.0.113.5")]);
        Assert.That(await places.IsElsewhereAsync("https://shop.example/", default), Is.True);
        Assert.That(await places.IsElsewhereAsync("https://shop.example/a", default), Is.True);
        Assert.That(asked, Is.EqualTo(1));
        (_clock.Now, fails) = (_clock.Now.AddHours(2), true);
        Assert.That(await places.IsElsewhereAsync("https://shop.example/", default), Is.True);
        Assert.That(asked, Is.EqualTo(2));
    }

    private sealed class Broken(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException("x", error);
    }

    [Test]
    public async Task A_name_that_cannot_be_found_is_only_certain_when_others_are()
    {
        async Task<WebsiteFailure> Of(SocketError error, bool finds)
        {
            using var http = new HttpClient(new Broken(new SocketException((int)error)));
            return (await new WebsiteChecker(http, _ => Task.FromResult(finds)).CheckAsync(new WebsiteSettings { Name = "x", Url = "https://shop.example/" }, default)).Failure;
        }

        Assert.That(await Of(SocketError.HostNotFound, true), Is.EqualTo(WebsiteFailure.NameNotFound));
        Assert.That(await Of(SocketError.HostNotFound, false), Is.EqualTo(WebsiteFailure.None));
        Assert.That(await Of(SocketError.ConnectionRefused, true), Is.EqualTo(WebsiteFailure.None));
    }

    [TestCase("localhost", -1, WebsiteFailure.CertificateExpired)]
    [TestCase("other.example", 30, WebsiteFailure.CertificateOfAnother)]
    public async Task A_real_connection_shows_what_is_wrong_with_a_certificate(string name, int validDays, WebsiteFailure expected)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-40), DateTimeOffset.UtcNow.AddDays(validDays));
        using var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var served = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var tls = new SslStream(client.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(certificate);
                _ = tls.ReadByte();
            }
            catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException)
            {
            }
        });

        var trust = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        trust.CustomTrustStore.Add(certificate);
        using var http = new HttpClient(new SocketsHttpHandler { SslOptions = { CertificateChainPolicy = trust } });
        var status = await new WebsiteChecker(http).CheckAsync(new WebsiteSettings { Name = "x", Url = $"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/" }, default);
        await served;
        Assert.That((status.Up, status.Failure), Is.EqualTo((false, expected)), status.Error);
    }
}
