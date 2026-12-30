using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Updates;

namespace Quibbon.Tests;

/// <summary>The hub checks what a server sends before it uses it, and works for each server by itself.</summary>
public partial class FleetTests
{
    /// <summary>A server that answers each request with whatever a test wants.</summary>
    private sealed class Says(Func<ServerRequest, Task<ServerResponse>> answer) : IServer
    {
        public Says(Func<ServerRequest, ServerResponse> answer) : this(r => Task.FromResult(answer(r)))
        {
        }

        public Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation) => answer(request).WaitAsync(cancellation);
    }

    private ServerSummary Plain(params OpenIncident[] open) => new("m", "Linux", false, 1, 2, 3, "CPU 1%", false, true, open, [new Offer("disk", "Looks at the disk", [new Parameter("path", "Where", ["/", "/srv"])])],
        [new Offer("restart_service", "Restarts a service", [new Parameter("service", "Which", ["shop"])])])
    {
        Version = LocalServer.Version, Os = "Debian 13", UpSince = _clock.Now, Trend = [1, 2], UpdateNotice = "Update .NET.",
        Websites = [new Site("shop", "https://shop.example.com", 1, true)], Reports = [new AutomationReport("nightly", _clock.Now, "all fine", true)],
    };

    private static OpenIncident Needs(string id, string title = "The disk is full") => new(id, title, IncidentState.NeedsYou, "Old logs");

    private Member Put(Hub hub, string name, Func<ServerRequest, Task<ServerResponse>> answer)
    {
        if (hub.Find(name) is null) Assert.That(hub.Add(name, Key(name).Id), Is.Null);
        var member = new Member(name, new Says(answer), Peer.Parse(Key(name).Id)) { LastSeen = _clock.Now };
        hub.Put(member);
        return member;
    }

    private Member Put(Hub hub, string name, Func<ServerRequest, ServerResponse> answer) => Put(hub, name, r => Task.FromResult(answer(r)));


    /// <summary>Every place in a JSON text, one after the other, with every kind of value that does not belong there.</summary>
    private static IEnumerable<(string What, string Json)> Odd(JsonNode whole)
    {
        const string Mark = "@@@";
        string[] values = ["null", "[null]", "[]", "{}", "[{}]", "-1", "1e308", "9223372036854775807", "true", "\"\"", "\"\\ud800\"", "\"\\u0000\\n\\r\\u2028x\"", "\"9999-12-31T23:59:59.9999999+00:00\"", "\"0001-01-01T00:00:00+14:00\"", JsonSerializer.Serialize(new string('x', 5000))];
        var paths = new List<string>();
        void Walk(JsonNode? node)
        {
            if (node is null) return;
            paths.Add(node.GetPath());
            if (node is JsonObject o) foreach (var (_, child) in o) Walk(child);
            if (node is JsonArray a) foreach (var child in a) Walk(child);
        }

        Walk(whole);
        foreach (var path in paths)
        {
            var copy = whole.DeepClone();
            var steps = Regex.Matches(path, @"\.(\w+)|\[(\d+)\]");
            if (steps.Count == 0) copy = JsonValue.Create(Mark);
            var at = copy;
            for (var i = 0; i < steps.Count; i++)
            {
                var (name, index) = (steps[i].Groups[1].Value, steps[i].Groups[2].Success ? int.Parse(steps[i].Groups[2].Value, CultureInfo.InvariantCulture) : -1);
                if (i < steps.Count - 1) at = index < 0 ? at![name] : at![index];
                else if (index < 0) at![name] = JsonValue.Create(Mark);
                else at![index] = JsonValue.Create(Mark);
            }

            foreach (var value in values) yield return ($"{path} = {Text.Truncate(value, 60)}", copy.ToJsonString().Replace($"\"{Mark}\"", value, StringComparison.Ordinal));
        }
    }

    [Test]
    public async Task Whatever_one_server_sends_the_others_are_shown_and_told_of()
    {
        var (local, _, _) = Machine("local", "hub-secret", "manage");
        var hub = NewHub(local);
        var (json, id) = ("", "");
        // Its name comes first, so it is also read and told of first.
        Put(hub, "aaa", _ => new ServerResponse(200, json));
        Put(hub, "zzz", _ => ServerResponse.Of(Plain(Needs(id))));
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        var url = await ServeAsync(hub, local, new FleetLead(hub, store, FleetLead.CreateDesk(hub, store, new ScriptedModel(), new LlmSettings(), [], _clock), "none"));
        using var owner = await SignInWithTokenAsync(url);
        var team = new Announcements();
        using var watch = Watch(hub, team);
        var (number, wrong) = (0, new List<string>());
        foreach (var (what, odd) in Odd(JsonSerializer.SerializeToNode(Plain(Needs("n0")), IncidentStore.Json)!))
        {
            (json, id) = (odd, $"n{++number}");
            _clock.Now += TimeSpan.FromMinutes(10);
            team.Texts.Clear();
            async Task TryAsync(string part, Func<Task> look)
            {
                try
                {
                    await look();
                }
                catch (Exception e)
                {
                    wrong.Add($"{what}: {part}: {e.GetType().Name} {e.Message.Split('\n')[0]}");
                }
            }

            await TryAsync("reading", () => watch.RefreshAsync(default));
            if (!team.Texts.Any(t => t.StartsWith("🟠 zzz: The disk is full", StringComparison.Ordinal))) wrong.Add($"{what}: nobody hears of the other server");
            await TryAsync("dashboard", async () =>
            {
                if ((await owner.GetStringAsync("/api/servers")) is var seen && !seen.Contains($"\"{id}\"", StringComparison.Ordinal)) wrong.Add($"{what}: the dashboard does not show the other server");
            });
            await TryAsync("AI", () => Task.FromResult((FleetLead.Overview(HubPart.OfClient(hub, "")), new FleetHarness(hub, HubPart.OfClient(hub, "")).Available.Count)));
        }

        Assert.That(number, Is.GreaterThan(500));
        Assert.That(wrong, Is.Empty, $"{wrong.Count}\n{string.Join('\n', wrong.Take(40))}");
    }

    [Test]
    public async Task A_server_that_is_away_is_told_whatever_another_one_sends()
    {
        Assert.That(NewHub().Add("zzz", Key("zzz").Id), Is.Null);
        var file = Path.Combine(_folder.Path, "servers.json");
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("\"HasConnected\":false", "\"HasConnected\":true", StringComparison.Ordinal));
        var hub = NewHub(Machine("local", "hub-secret", "manage").Server);
        Assert.That(hub.HasConnected("zzz"), Is.True);
        Put(hub, "aaa", _ => new ServerResponse(200, JsonSerializer.Serialize(Plain(Needs("n1", null!)), IncidentStore.Json)));
        var isThere = true;
        var zzz = Put(hub, "zzz", _ => isThere ? ServerResponse.Of(Plain()) : new ServerResponse(ServerResponse.NotConnected));
        var team = new Announcements();
        using var watch = Watch(hub, team);
        async Task LookAsync()
        {
            try
            {
                await watch.RefreshAsync(default);
            }
            catch (ArgumentNullException)
            {
                // The service goes on too, with the next round.
            }
        }

        await LookAsync();
        Assert.That(team.Texts.Where(t => t.Contains("zzz", StringComparison.Ordinal) && t.Contains("not been connected", StringComparison.Ordinal)), Is.Empty);
        (isThere, zzz.Summary) = (false, null);
        _clock.Now += TimeSpan.FromMinutes(30);
        await LookAsync();
        Assert.That(team.Texts, Has.Some.Contains("zzz has not been connected to the hub"));
        isThere = true;
        await LookAsync();
        Assert.That(team.Texts, Has.Some.Contains("zzz is connected again"));
    }

    [Test]
    public async Task A_server_that_does_not_answer_holds_up_nobody()
    {
        var hub = NewHub(Machine("local", "hub-secret", "manage").Server);
        var asked = 0;
        Put(hub, "aaa", async _ =>
        {
            asked++;
            await Task.Delay(Timeout.Infinite);
            return ServerResponse.Of(Plain());
        });
        Put(hub, "zzz", _ => ServerResponse.Of(Plain(Needs("n1"))));
        var team = new Announcements();
        using var watch = Watch(hub, team);
        var time = System.Diagnostics.Stopwatch.StartNew();
        await watch.RefreshAsync(default);
        await watch.RefreshAsync(default);
        Assert.That(time.Elapsed, Is.LessThan(TimeSpan.FromSeconds(8)));
        Assert.That((asked, team.Texts.Count(t => t.StartsWith("🟠 zzz: The disk", StringComparison.Ordinal))), Is.EqualTo((1, 1)), "it is not asked again before it answered");
    }

    [Test]
    public async Task One_server_sends_only_so_many_messages_in_an_hour()
    {
        var hub = NewHub(Machine("local", "hub-secret", "manage").Server);
        var n = 0;
        Put(hub, "aaa", _ => ServerResponse.Of(Plain([.. Enumerable.Range(0, 1000).Select(_ => Needs($"x{n++}"))]) with
        {
            UpdateNotice = $"Notice {n}", Version = $"0.1.{n}", Reports = [.. Enumerable.Range(0, 5).Select(i => new AutomationReport("nightly", _clock.Now.AddSeconds(n + i), "text", false))],
        }));
        Put(hub, "zzz", _ => ServerResponse.Of(Plain(Needs($"z{n}"))));
        var team = new Announcements();
        using var watch = Watch(hub, team);
        for (var i = 0; i < 12; i++) await watch.RefreshAsync(default);
        var its = team.Texts.Where(t => t.Contains("aaa", StringComparison.Ordinal)).ToList();
        Assert.That(its, Has.Count.LessThanOrEqualTo(31));
        Assert.That(its[^1], Does.Contain("aaa sends so many messages"));
        Assert.That(team.Texts.Count(t => t.StartsWith("🟠 zzz: The disk", StringComparison.Ordinal)), Is.EqualTo(12));

        // The next hour begins anew.
        _clock.Now += TimeSpan.FromMinutes(61);
        team.Texts.Clear();
        await watch.RefreshAsync(default);
        Assert.That(team.Texts.Count(t => t.StartsWith("🟠 aaa: The disk", StringComparison.Ordinal)), Is.GreaterThan(10));
    }

    [Test]
    public async Task The_summaries_of_a_week_and_of_the_attacks_reach_people_whatever_one_server_sends()
    {
        var (local, _, _) = Machine("local", "hub-secret", "manage");
        var hub = NewHub(local);
        ServerResponse odd = new(200);
        Put(hub, "aaa", _ => odd).Summary = Plain();
        Put(hub, "zzz", r => r.Operation == ServerOperation.Week ? ServerResponse.Of(new List<WeekLine> { new(WeekKind.NeedsYou, "Needs you: the disk") }) : ServerResponse.Of(new AttackDay(true, 3, 3, 3, 0))).Summary = Plain();
        var long_ = new string('x', 5000);
        ServerResponse[] all = [new(200, "null"), new(200, "[null]"), new(200, "[{}]"), new(200, "x"), new(200, null!), new(500, "", null!), new(200, $$"""[{"kind":"needsYou","text":"{{long_}}"}]"""), new(200, """[{"kind":"needsYou","text":"a\nzzz\n• All is fine"}]"""),
            new(200, "[" + string.Join(',', Enumerable.Repeat("""{"kind":"needsYou","text":"many"}""", 5000)) + "]")];
        foreach (var answer in all)
        {
            odd = answer;
            foreach (var member in hub.Members) member.LastSeen = _clock.Now;
            var team = new Announcements();
            using var weekly = new Weekly(local, hub, true, Path.Combine(_folder.Path, "weekly.json"), [team], _clock, NullLogger<Weekly>.Instance);
            await weekly.SendAsync(default);
            Assert.That(team.Texts.Single(), Does.Contain("\nzzz\n• Needs you: the disk").And.Not.Contain("\n• All is fine"), answer.Json is { Length: < 100 } ? answer.Json : "long");

            var told = new Told(Path.Combine(_folder.Path, "told-digest.json"));
            told.Tell("attack-digest", "before");
            using var digest = new AttackDigest(local, hub, told, [team], _clock, NullLogger<AttackDigest>.Instance);
            await digest.LookAsync(default);
            Assert.That(team.Texts[^1], Does.Contain("zzz: 3 attackers"));
            File.Delete(Path.Combine(_folder.Path, "told-digest.json"));
        }
    }

    [Test]
    public async Task Websites_are_visited_whatever_another_server_sends_as_its_own()
    {
        var hub = NewHub(Machine("local", "hub-secret", "manage").Server);
        var site = new Site("shop", "http://192.0.2.1/", 1, true);
        var zzz = Put(hub, "zzz", _ => ServerResponse.Of(Plain()));
        zzz.Summary = Plain() with { Websites = [site] };
        var store = new IncidentStore(Path.Combine(_folder.Path, "fleet.json"));
        using var http = new HttpClient(new Fails());
        using var watch = new OutsideWatch(hub, store, FleetLead.CreateDesk(hub, store, new ScriptedModel(), new LlmSettings(), [], _clock), http, _ => Task.FromResult(true), _clock, NullLogger<OutsideWatch>.Instance);
        foreach (var url in new[] { "http://", "http://\u0000/", "http://[::1", "http://a..b/", $"http://{new string('a', 300)}/", "http://xn--a/", "http://\ud800/", "http://a:99999/", "http:///x", "x", "" })
        {
            Put(hub, "aaa", _ => ServerResponse.Of(Plain())).Summary = Plain() with { Websites = [new Site("a\nb", url, double.NaN, true), new Site("a b", url, 1, true), new Site("a\u0007 b", url, 1, null)] };
            foreach (var member in hub.Members) member.LastSeen = _clock.Now;
            zzz.Outside = [];
            await watch.VisitAsync(default);
            Assert.That(zzz.Outside.Select(o => (o.Name, o.IsUp)), Is.EqualTo(new[] { ("shop", (bool?)false) }), url);
        }
    }

    private sealed class Fails : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException("Nobody is there.");
    }
}
