using System.Net;
using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Rules;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Tests;

public class ImageTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private readonly FakeClock _clock = new();
    private readonly Settings _settings = new() { Monitor = { Services = ["nginx", "docker:shop"] } };
    private readonly Dictionary<string, string> _answers = [];
    private readonly List<string> _requests = [];
    private TempFolder _folder = null!;
    private DockerClient _docker = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _answers.Clear();
        _requests.Clear();
        _docker = new DockerClient(new HttpClient(new Answers(_answers, _requests)) { BaseAddress = new Uri("http://docker/") });
        _answers["GET /containers/shop/json"] = $$$$"""{"Id":"{{{{Id}}}}","Image":"sha256:old","Config":{"Image":"shop/web:2","Labels":{}},"State":{"Status":"running","Running":true}}""";
        _answers["GET /images/sha256%3Aold/json"] = """{"Id":"sha256:old","Created":"2026-11-02T08:00:00Z","RepoDigests":["shop/web@sha256:aaaaaaaaaaaaaaaa"],"Config":{"Labels":{"org.opencontainers.image.version":"2.1"}}}""";
        _answers["GET /distribution/shop%2Fweb%3A2/json"] = """{"Descriptor":{"digest":"sha256:bbbbbbbbbbbbbbbb"}}""";
        _answers["GET /containers/json"] = "[]";
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    /// <summary>Answers with what the test wrote down, and otherwise that there is no such thing.</summary>
    private sealed class Answers(Dictionary<string, string> answers, List<string> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var what = $"{request.Method} {request.RequestUri!.PathAndQuery}";
            requests.Add(what);
            return Task.FromResult(answers.TryGetValue(what, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"There is none"}""") });
        }
    }

    private ImageWatch Watch() => new(_settings, _docker, Path.Combine(_folder.Path, "images.json"), _clock);

    [TestCase("postgres", "postgres:latest"), TestCase("postgres:17", "postgres:17"), TestCase("localhost:5000/a/b", "localhost:5000/a/b:latest"), TestCase("ghcr.io/a/b:2.1", "ghcr.io/a/b:2.1")]
    [TestCase("a@sha256:12", null), TestCase("a:1@sha256:12", null), TestCase("sha256:12", null), TestCase("", null)]
    public void The_name_of_an_image(string text, string? expected) => Assert.That(ImageName.Parse(text)?.ToString(), Is.EqualTo(expected));

    [Test]
    public async Task A_newer_image_is_told_after_some_days_also_when_Quibbon_restarts()
    {
        var first = await Watch().ReadAsync(default);
        Assert.That(first.Findings, Is.Empty);
        Assert.That(first.Lines.Single(), Does.Contain("there is a newer one of shop/web:2, known for 0 days"));

        _clock.Now += TimeSpan.FromDays(7);
        var finding = (await Watch().ReadAsync(default)).Findings.Single();
        Assert.That((finding.Name, finding.Title), Is.EqualTo(("shop", "There is a newer image for container shop")));
        Assert.That(finding.Details, Does.Contain("from 2026-11-02, version 2.1"));

        _settings.Monitor.Containers.IgnoreImages = ["shop"];
        Assert.That((await Watch().ReadAsync(default)).Lines, Is.Empty);
        _settings.Monitor.Containers.IgnoreImages = [];
    }

    [Test]
    public async Task The_publisher_is_asked_twice_a_day_at_most()
    {
        var watch = Watch();
        for (var i = 0; i < 13; i++)
        {
            await watch.ReadAsync(default);
            _clock.Now += TimeSpan.FromHours(1);
        }

        Assert.That(_requests.Count(r => r.Contains("/distribution/", StringComparison.Ordinal)), Is.EqualTo(2));
    }

    [Test]
    public async Task No_alarm_without_an_answer_and_none_for_an_image_that_somebody_went_back_from()
    {
        var offered = _answers["GET /distribution/shop%2Fweb%3A2/json"];
        await Watch().ReadAsync(default);
        _clock.Now += TimeSpan.FromDays(8);
        _answers.Remove("GET /distribution/shop%2Fweb%3A2/json");
        var unknown = await Watch().ReadAsync(default);
        Assert.That(unknown.Findings, Is.Empty);
        Assert.That(unknown.Lines.Single(), Does.Contain("not known").And.Contain("There is none"));

        // It still counts from the first day.
        _answers["GET /distribution/shop%2Fweb%3A2/json"] = offered;
        Assert.That((await Watch().ReadAsync(default)).Findings, Has.Count.EqualTo(1));

        _answers["GET /containers/shop/json"] = _answers["GET /containers/shop/json"].Replace("\"Labels\":{}", "\"Labels\":{\"quibbon.refused-image\":\"sha256:bbbbbbbbbbbbbbbb\"}", StringComparison.Ordinal);
        Assert.That((await Watch().ReadAsync(default)).Lines, Is.EqualTo(new[] { "Container images: 1 is the newest" }));
        // Also when it was undone before version 0.46.0, under the name from then.
        _answers["GET /containers/shop/json"] = _answers["GET /containers/shop/json"].Replace("quibbon.refused", "guardkeep.refused", StringComparison.Ordinal);
        Assert.That((await Watch().ReadAsync(default)).Lines, Is.EqualTo(new[] { "Container images: 1 is the newest" }));
        _answers["GET /distribution/shop%2Fweb%3A2/json"] = offered.Replace("bbbb", "cccc", StringComparison.Ordinal);
        Assert.That((await Watch().ReadAsync(default)).Lines.Single(), Does.Contain("there is a newer one"));
    }

    [Test]
    public async Task An_image_that_was_made_here_has_no_publisher()
    {
        _answers["GET /images/sha256%3Aold/json"] = """{"Id":"sha256:old","RepoDigests":[]}""";
        Assert.That(await Watch().ReadAsync(default), Has.Property("Findings").Empty.And.Property("Lines").Empty);
        Assert.That(_requests.Any(r => r.Contains("/distribution/", StringComparison.Ordinal)), Is.False);
    }

    private async Task<string> RefusalAsync()
    {
        using var changes = new ServerChanges(null!, null!, _docker, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock, Path.Combine(_folder.Path, "changes.json"));
        var action = new UpdateContainerAction(_settings, _docker, changes);
        try
        {
            await action.PlanAsync(Arguments.Check(action.Parameters, new Dictionary<string, string> { ["container"] = "shop" }), new ActionContext([]), default);
            return "";
        }
        catch (RejectedException e)
        {
            return e.Message;
        }
    }

    private void Container(string from, string to)
    {
        const string Key = "GET /containers/shop/json";
        Assert.That(_answers[Key], Does.Contain(from));
        _answers[Key] = _answers[Key].Replace(from, to, StringComparison.Ordinal);
    }

    [Test]
    public async Task What_could_not_be_replaced_or_would_lose_data_is_refused()
    {
        _answers["GET /containers/shop/json?size=true"] = """{"SizeRw":5000}""";
        _answers["GET /containers/shop/changes"] = """[{"Path":"/run","Kind":0},{"Path":"/run/x.db","Kind":1},{"Path":"/srv/notes.txt","Kind":1}]""";
        Assert.That(await RefusalAsync(), Is.Empty);

        _answers["GET /containers/shop/changes"] = """[{"Path":"/app/data/shop.sqlite","Kind":1}]""";
        Assert.That(await RefusalAsync(), Does.Contain("/app/data/shop.sqlite").And.Contain("lose it"));
        _answers["GET /containers/shop/changes"] = "[]";
        _answers["GET /containers/shop/json?size=true"] = """{"SizeRw":5000000000}""";
        Assert.That(await RefusalAsync(), Does.Contain("outside its volumes"));
        _answers["GET /containers/shop/json?size=true"] = "{}";

        _answers["GET /containers/json"] = $$$$"""[{"Names":["/vpn-user"],"HostConfig":{"NetworkMode":"container:{{{{Id}}}}"}}]""";
        Assert.That(await RefusalAsync(), Does.Contain("vpn-user uses the network of shop"));
        _answers["GET /containers/json"] = "[]";

        Container("\"Labels\":{}", "\"Labels\":{\"com.docker.swarm.task\":\"\"}");
        Assert.That(await RefusalAsync(), Does.Contain("cluster"));
        Container("{\"com.docker.swarm.task\":\"\"}", "{}");
        _answers["GET /distribution/shop%2Fweb%3A2/json"] = """{"Descriptor":{"digest":"sha256:aaaaaaaaaaaaaaaa"}}""";
        Assert.That(await RefusalAsync(), Does.Contain("already has the newest"));
        Container("\"Running\":true", "\"Running\":false");
        Assert.That(await RefusalAsync(), Does.Contain("does not run"));
    }

    [Test]
    public async Task The_image_from_before_is_found_under_the_former_name_and_only_newer_marks_stop_the_way_back()
    {
        var path = Path.Combine(_folder.Path, "changes.json");
        await File.WriteAllTextAsync(path, $$$"""[{"Id":"one","Kind":4,"Subject":"shop","Title":"t","At":"{{{_clock.Now:O}}}","Data":{}},{"Id":"two","Kind":2,"Subject":"80","Title":"p","At":"{{{_clock.Now:O}}}","Data":{}}]""");
        Assert.That(ServerChanges.MarkedSince(path, _clock.Now).Select(c => c.Id), Is.EqualTo(new[] { "one" }));
        Assert.That(ServerChanges.MarkedSince(path, _clock.Now.AddSeconds(1)), Is.Empty);

        _answers["GET /images/guardkeep-before%3Aone/json"] = """{"Id":"sha256:old"}""";
        using var changes = new ServerChanges(null!, null!, _docker, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock, path);
        _clock.Now += TimeSpan.FromDays(15);
        await changes.ForgetOldAsync(default);
        Assert.That(_requests, Does.Contain("DELETE /images/guardkeep-before%3Aone"));
    }

    [Test]
    public async Task A_container_that_somebody_replaced_since_stays_as_it_is()
    {
        var path = Path.Combine(_folder.Path, "changes.json");
        await File.WriteAllTextAsync(path, $$$"""[{"Id":"one","Kind":4,"Subject":"shop","Title":"t","At":"{{{_clock.Now:O}}}","Data":{"old":"another","image":"shop/web:2","oldImage":"sha256:old","body":"{}","networks":"{}","restart":"{}","digest":"x"}}]""");
        using var changes = new ServerChanges(null!, null!, _docker, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock, path);

        Assert.That(() => changes.UndoAsync("one", "ale", default), Throws.TypeOf<ActionFailedException>().With.Message.Contains("Somebody has replaced"));
        await changes.RestoreAsync(default);
        Assert.That(_requests.Where(r => !r.StartsWith("GET", StringComparison.Ordinal)), Is.Empty);
        Assert.That(changes.All, Has.Count.EqualTo(1));

        _clock.Now += TimeSpan.FromDays(15);
        await changes.ForgetOldAsync(default);
        Assert.That(changes.All, Is.Empty);
        Assert.That(_requests, Does.Contain("DELETE /images/quibbon-before%3Aone"));
    }

    [Test]
    public void The_new_container_is_like_the_old_one_but_for_what_came_from_the_image()
    {
        var image = JsonNode.Parse("""{"Config":{"Env":["PATH=/bin","PG_MAJOR=17"],"Cmd":["serve"],"Entrypoint":["start"],"User":"app","WorkingDir":"/app","ExposedPorts":{"80/tcp":{}},"Volumes":{"/data":{}},"Labels":{"made-by":"shop"}}}""")!;
        var container = JsonNode.Parse($$$$$"""
            {"Id":"{{{{{Id}}}}}","Image":"sha256:old",
             "Config":{"Hostname":"0123456789ab","MacAddress":"02:42","User":"app","Env":["PG_MAJOR=17","PASSWORD=secret","PATH=/bin"],"Cmd":["serve"],"Entrypoint":["start"],"WorkingDir":"/srv","ExposedPorts":{"80/tcp":{},"81/tcp":{}},"Volumes":{"/data":{}},
                       "Labels":{"made-by":"shop","com.docker.compose.project":"shop","quibbon.update":"x","guardkeep.update":"y"}},
             "HostConfig":{"NetworkMode":"shop_default","Binds":["/srv/conf:/conf:ro"],"Mounts":[{"Type":"volume","Target":"/cache"}],"Links":["/db:/shop/database"],"RestartPolicy":{"Name":"always"}},
             "Mounts":[{"Type":"bind","Source":"/srv/conf","Destination":"/conf"},{"Type":"volume","Name":"f00d","Destination":"/data","RW":true},{"Type":"volume","Name":"cafe","Destination":"/cache","RW":true}],
             "NetworkSettings":{"Networks":{"extra":{"Aliases":null,"IPAMConfig":{"IPv4Address":"10.0.0.9"}},"shop_default":{"Aliases":["web","0123456789ab"],"IPAddress":"172.18.0.2","NetworkID":"n"}}}}
            """)!;

        var data = ContainerUpdates.Remember(container, image, new ImageName("shop/web", "2"), "sha256:b");

        var expected = JsonNode.Parse("""
            {"Env":["PASSWORD=secret"],"WorkingDir":"/srv","ExposedPorts":{"81/tcp":{}},"Volumes":{},"Labels":{"com.docker.compose.project":"shop"},
             "NetworkingConfig":{"EndpointsConfig":{"shop_default":{"IPAMConfig":null,"Links":null,"DriverOpts":null,"Aliases":["web"]}}},
             "HostConfig":{"NetworkMode":"shop_default","Binds":["/srv/conf:/conf:ro","f00d:/data"],"Mounts":[{"Type":"volume","Target":"/cache","Source":"cafe"}],"Links":["db:database"],"RestartPolicy":{"Name":"always"}}}
            """);
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(data["body"]), expected), Is.True, data["body"]);
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(data["networks"]), JsonNode.Parse("""{"extra":{"IPAMConfig":{"IPv4Address":"10.0.0.9"},"Links":null,"DriverOpts":null,"Aliases":null}}""")), Is.True, data["networks"]);
        Assert.That(data["restart"], Is.EqualTo("""{"Name":"always"}"""));
    }

    [Test]
    public void With_the_network_of_the_server_nothing_is_said_about_networks()
    {
        var container = JsonNode.Parse($$$$$"""{"Id":"{{{{{Id}}}}}","Image":"i","Config":{"Hostname":"server1","Env":null},"HostConfig":{"NetworkMode":"host"},"NetworkSettings":{"Networks":{"host":{}}}}""")!;
        var (body, networks) = ContainerUpdates.BodyOf(container, JsonNode.Parse("""{"Config":null}""")!);
        Assert.That((body.ContainsKey("Hostname"), body.ContainsKey("NetworkingConfig"), networks.Count), Is.EqualTo((false, false, 0)));
    }

    /// <summary>Stands for the update, with or without a reason against it.</summary>
    private sealed class FakeUpdate(string? refusal) : IServerAction
    {
        public string Name => UpdateContainerAction.ActionName;
        public string Description => "";
        public bool AlwaysAsks => true;
        public IReadOnlyList<Parameter> Parameters => [new("container", "")];
        public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation) =>
            refusal is null ? Task.FromResult(new ActionPlan($"Update {arguments["container"]}", _ => Task.FromResult("done"))) : throw new RejectedException(refusal);
    }

    [TestCase(null), TestCase("It belongs to a cluster.")]
    public async Task A_newer_image_is_proposed_without_the_LLM_and_never_installed_alone(string? refusal)
    {
        var store = new IncidentStore(Path.Combine(_folder.Path, "incidents.json"));
        var settings = new HarnessSettings { DryRun = false, Modes = { [UpdateContainerAction.ActionName] = "auto" } };
        using var harness = new Harness([new FakeUpdate(refusal)], settings, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock);
        // This model has nothing to say, so asking it would fail.
        var desk = new IncidentDesk(store, new ProbeCatalog([]), new FirstChecks(_settings), harness, new ScriptedModel(), new LlmSettings { MaxInvestigationsPerHour = 0 }, [], _clock);
        const string Key = "watch:images:shop";
        desk.Apply(new RuleChanges([new Problem(Key, "There is a newer image for container shop", "It waits.")], []), new RuleEngine(_settings.Monitor));

        await desk.InvestigateAsync(store.FindOpen(Key)!.Id, default, askLlm: false);

        var incident = store.FindOpen(Key)!;
        Assert.That(incident.Diagnosis!.Summary, Is.EqualTo("It waits."));
        if (refusal is null) Assert.That((incident.State, incident.Proposals.Single().Preview), Is.EqualTo((IncidentState.WaitingForApproval, "Update shop")));
        else Assert.That((incident.State, incident.Diagnosis.Steps.Single().Text.Contains(refusal, StringComparison.Ordinal)), Is.EqualTo((IncidentState.NeedsYou, true)));
    }
}
