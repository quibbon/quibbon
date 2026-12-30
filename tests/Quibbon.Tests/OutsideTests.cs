using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Metrics;

namespace Quibbon.Tests;

public class OutsideTests
{
    private const string Diagnosis = """{"step":"diagnosis","check":"none","summary":"the firewall is closed","cause":"x","severity":"high","actions":[]}""";

    private sealed class Web : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpResponseMessage>> Sites { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(Sites[request.RequestUri!.Host]());
    }

    private static HttpResponseMessage Good() => new(HttpStatusCode.OK);
    private static HttpResponseMessage Refused() => throw new HttpRequestException("x", new IOException("Connection refused"));
    private static HttpResponseMessage Private() => throw new HttpRequestException("x", new NotPublicException());

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private Web _web = null!;
    private Hub _hub = null!;
    private IncidentStore _store = null!;
    private FakeNotifier _notifier = null!;
    private ScriptedModel _model = null!;
    private IncidentDesk _desk = null!;
    private OutsideWatch _watch = null!;
    private Attacks.RulesFirst? _rulesFirst;
    private bool _online;

    [SetUp]
    public void SetUp()
    {
        _rulesFirst = null;
        (_folder, _web, _notifier, _online, _clock.Now) = (new TempFolder(), new Web(), new FakeNotifier(), true, new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));
        _hub = new Hub(Path.Combine(_folder.Path, "servers.json"), null, _clock);
        Start();
    }

    [TearDown]
    public void TearDown()
    {
        _watch.Dispose();
        _web.Dispose();
        _folder.Dispose();
    }

    private void Start()
    {
        _store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        _model = new ScriptedModel(Diagnosis);
        _desk = FleetLead.CreateDesk(_hub, _store, _model, new LlmSettings(), [_notifier], _clock, rulesFirst: _rulesFirst);
        _watch = new OutsideWatch(_hub, _store, _desk, new HttpClient(_web, disposeHandler: false), _ => Task.FromResult(_online), _clock, NullLogger<OutsideWatch>.Instance);
    }

    /// <summary>A server that is online for the hub, whose site works on the server itself.</summary>
    private Member Server(string name, string id, params Site[] sites)
    {
        if (_hub.Find(name) is null) Assert.That(_hub.Add(name, new string(id[0], 64)), Is.Null);
        var member = _hub.Find(name)!;
        member.Summary = new ServerSummary(name, "Linux", true, 0, 0, 0, "", false, false, [], [], []) { Websites = sites };
        return member;
    }

    private static Site Shop(bool? isUp = true, string url = "https://shop.example/") => new("shop", url, 1, isUp);

    private async Task VisitAsync(int minutes)
    {
        for (var i = 0; i < minutes; i++)
        {
            _clock.Now += TimeSpan.FromMinutes(1);
            await _watch.VisitAsync(default);
        }
    }

    // Without a connection a member is offline, so the tests that need one that is online use the server's own stand-in.
    private sealed class Online : IServer
    {
        public Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation) => Task.FromResult(ServerResponse.NotFound);
    }

    private Member OnlineServer(string name, params Site[] sites)
    {
        var member = new Member(name, new Online(), new Peer("", 0, new string('c', 64))) { Summary = new ServerSummary(name, "Linux", true, 0, 0, 0, "", false, false, [], [], []) { Websites = sites } };
        _hub.Put(member);
        return member;
    }

    [Test]
    public async Task A_site_that_is_down_for_visitors_is_investigated_and_closed_again()
    {
        var web = OnlineServer("web1", Shop());
        _web.Sites["shop.example"] = Refused;
        await VisitAsync(2);
        Assert.That(_store.All, Is.Empty, "a short break is no outage");
        await VisitAsync(3);

        var incident = _store.All.Single();
        Assert.That(incident.Title, Is.EqualTo("Website shop of web1 is down for visitors"));
        Assert.That(incident.Entries[0].Text, Does.Contain("Connection refused").And.Contain("On the server web1 itself it works"));
        Assert.That(web.Outside.Single(), Is.EqualTo(new OutsideStatus("shop", false, web.Outside[0].LatencyMs, "Connection refused")));
        await _desk.InvestigateAsync(incident.Id, default);
        Assert.That(_store.Find(incident.Id)!.Diagnosis!.Summary, Is.EqualTo("the firewall is closed"));

        // The hub starts again meanwhile, and does not tell it twice.
        _watch.Dispose();
        Start();
        await VisitAsync(5);
        Assert.That(_store.All, Has.Count.EqualTo(1));

        _web.Sites["shop.example"] = Good;
        await VisitAsync(1);
        Assert.That(_store.All.Single().State, Is.EqualTo(IncidentState.Resolved));
        Assert.That(_notifier.Sent.Select(s => s.Headline), Is.EqualTo(new[] { "New problem", "Diagnosis", "Resolved" }));
    }

    /// <summary>What one website really did on two days: it did not answer for some minutes, four times, and was back each time.</summary>
    [TestCase(true, 0)]
    [TestCase(null, 1)]
    public async Task Four_outages_that_ended_by_themselves_cost_little(bool? isElsewhere, int answers)
    {
        _rulesFirst = new Attacks.RulesFirst(null);
        _watch.Dispose();
        Start();
        OnlineServer("web1", Shop() with { IsElsewhere = isElsewhere });
        foreach (var minutes in new[] { 4, 11, 4, 6 })
        {
            _web.Sites["shop.example"] = () => throw new HttpRequestException("x", new IOException("No answer"));
            for (var i = 0; i < minutes; i++)
            {
                await VisitAsync(1);
                foreach (var due in _store.All.Where(o => o.State == IncidentState.Queued).ToList()) await _desk.InvestigateAsync(due.Id, default);
            }

            _web.Sites["shop.example"] = Good;
            await VisitAsync(300);
        }

        Assert.That(_store.All.Select(i => i.State), Is.EqualTo(Enumerable.Repeat(IncidentState.Resolved, 4)));
        Assert.That(_model.Requests, Has.Count.EqualTo(answers));
        Assert.That(_store.All.All(i => i.Diagnosis is not null));
        Assert.That(_notifier.Sent.Count(s => s.Headline == "New problem"), Is.EqualTo(4));
        Assert.That(_store.All[0].Entries[0].Text, isElsewhere == true ? Does.Contain("hosted elsewhere").And.Not.Contain("firewall") : Does.Contain("a firewall"));
    }

    [Test]
    public async Task An_investigation_begins_with_what_the_server_of_the_website_has()
    {
        var web = OnlineServer("web1", Shop());
        web.Summary = web.Summary! with { Checks = [new Offer("recent_changes", "x", []), new Offer("history", "x", [])] };
        _web.Sites["shop.example"] = Refused;
        await VisitAsync(5);
        await _desk.InvestigateAsync(_store.All.Single().Id, default);
        var checks = _store.All.Single().Entries.Where(e => e.Kind is EntryKind.Check or EntryKind.Rejected).Select(e => e.Title).ToList();
        Assert.That(checks.Where(c => c.Contains("web1", StringComparison.Ordinal) && !c.StartsWith("overview", StringComparison.Ordinal)).Count(), Is.EqualTo(2), string.Join(" | ", checks));
        Assert.That(_store.All.Single().Entries.Any(e => e.Text.Contains("is missing", StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task Without_internet_the_hub_says_nothing()
    {
        var web = OnlineServer("web1", Shop());
        (_web.Sites["shop.example"], _online) = (Refused, false);
        await VisitAsync(10);
        Assert.That(_store.All, Is.Empty);
        Assert.That(web.Outside.Single().IsUp, Is.Null);

        // What is open stays open.
        _online = true;
        await VisitAsync(4);
        _online = false;
        await VisitAsync(4);
        Assert.That(_store.All.Single().State, Is.Not.EqualTo(IncidentState.Resolved));
    }

    [Test]
    public async Task What_people_already_hear_of_is_not_told_twice()
    {
        OnlineServer("web1", Shop(isUp: false));
        Server("gone", "d", Shop(url: "https://gone.example/"));
        (_web.Sites["shop.example"], _web.Sites["gone.example"]) = (Refused, Refused);
        await VisitAsync(10);
        Assert.That(_store.All, Is.Empty);
    }

    [Test]
    public async Task A_server_cannot_send_the_hub_anywhere()
    {
        var web = OnlineServer("web1", [Shop(url: "http://192.168.1.1/reboot"), new("file", "file:///etc/passwd", 0, true), new("user", "https://a:b@shop.example/", 0, true), .. Enumerable.Range(0, 50).Select(i => new Site($"s{i}", "http://192.168.1.1/", double.NaN, true))]);
        _web.Sites["192.168.1.1"] = Private;
        await VisitAsync(5);
        Assert.That(web.Outside, Has.Count.EqualTo(20));
        Assert.That(web.Outside.Select(o => o.IsUp), Is.All.Null);
        Assert.That(_store.All, Is.Empty);
    }

    [TestCase("127.0.0.1", false), TestCase("192.168.20.1", false), TestCase("10.0.0.1", false), TestCase("172.20.0.1", false), TestCase("100.100.20.30", false), TestCase("169.254.169.254", false), TestCase("0.0.0.0", false)]
    [TestCase("::1", false), TestCase("::ffff:192.168.1.1", false), TestCase("fd00::1", false), TestCase("fe80::1", false), TestCase("64:ff9b::c0a8:101", false), TestCase("2002:c0a8:101::1", false)]
    [TestCase("1.1.1.1", true), TestCase("2606:4700:4700::1111", true)]
    public void Only_public_addresses_are_visited(string address, bool isPublic) => Assert.That(OutsideNetwork.IsPublic(IPAddress.Parse(address)), Is.EqualTo(isPublic));

    [Test]
    public void The_real_client_refuses_this_machine()
    {
        using var http = OutsideNetwork.CreateClient();
        foreach (var url in new[] { "http://127.0.0.1:1/", "http://localhost:1/", "http://[::1]:1/" })
            Assert.That(async () => await new WebsiteChecker(http).CheckAsync(new WebsiteSettings { Name = "x", Url = url }, default), Throws.TypeOf<NotPublicException>(), url);
    }
}
