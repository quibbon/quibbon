using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Guardkeep.Metrics;
using Guardkeep.Platform;
using Guardkeep.Rules;

namespace Guardkeep.Tests;

public class ContainerTests
{
    /// <summary>Answers like Docker for the containers it is given.</summary>
    private sealed class FakeDocker(Dictionary<string, string> containers) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public byte[] Log { get; init; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            var parts = request.RequestUri.AbsolutePath.Trim('/').Split('/');
            if (!containers.TryGetValue(parts[1], out var json)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"No such container"}""") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = parts[2] == "logs" ? new ByteArrayContent(Log) : new StringContent(json) });
        }
    }

    private static (DockerClient Client, FakeDocker Docker) Docker(string json, params byte[] log)
    {
        var docker = new FakeDocker(new() { ["shop"] = json }) { Log = log };
        return (new DockerClient(new HttpClient(docker) { BaseAddress = new Uri("http://docker/") }), docker);
    }

    private static byte[] Frame(string text) => [1, 0, 0, 0, 0, 0, 0, (byte)Encoding.UTF8.GetByteCount(text), .. Encoding.UTF8.GetBytes(text)];

    [TestCase("""{"State":{"Status":"running"}}""", ServiceState.Running)]
    [TestCase("""{"State":{"Status":"running","Health":{"Status":"starting"}}}""", ServiceState.Running)]
    [TestCase("""{"State":{"Status":"running","Health":{"Status":"unhealthy"}}}""", ServiceState.Unhealthy)]
    [TestCase("""{"State":{"Status":"restarting"}}""", ServiceState.Stopped)]
    [TestCase("""{"State":{"Status":"exited"}}""", ServiceState.Stopped)]
    [TestCase("null", ServiceState.NotFound)]
    public void The_state_of_a_container(string json, ServiceState expected) => Assert.That(DockerContainers.State(JsonNode.Parse(json)), Is.EqualTo(expected));

    [Test]
    public async Task A_description_has_the_log_but_no_secrets()
    {
        var (client, _) = Docker("""{"Config":{"Image":"shop:1","Env":["DB_PASSWORD=hunter22"],"Cmd":["--key=hunter22"]},"State":{"Status":"exited","ExitCode":137,"OOMKilled":true}}""", [.. Frame("first\nsec"), .. Frame("ond\n")]);

        var text = await new DockerContainers(client).DescribeAsync("docker:shop", default);

        Assert.That(text, Does.Contain("Last exit code: 137, killed because it ran out of memory").And.Contain("first\nsecond"));
        Assert.That(text, Does.Not.Contain("hunter22"));
    }

    [Test]
    public async Task A_container_that_crashes_again_was_not_restarted()
    {
        var (client, docker) = Docker("""{"State":{"Status":"exited"}}""");

        Assert.That(() => new DockerContainers(client).RestartAsync("docker:shop", default), Throws.TypeOf<ProcessFailedException>().With.Message.Contains("is now Stopped"));
        Assert.That(docker.Requests[0], Is.EqualTo("POST /containers/shop/restart"));
        Assert.That(await new DockerContainers(client).GetStateAsync("docker:other", default), Is.EqualTo(ServiceState.NotFound));
        Assert.That(() => client.LogAsync("other", 5, default), Throws.TypeOf<ProcessFailedException>());
    }

    [Test]
    public async Task Names_decide_who_is_asked()
    {
        var (system, containers) = (new FakeServices(), new FakeServices());
        var both = new ServicesAndContainers(system, containers);
        await both.RestartAsync("nginx", default);
        await both.RestartAsync("docker:shop", default);

        Assert.That((system.Restarted.Single(), containers.Restarted.Single()), Is.EqualTo(("nginx", "docker:shop")));
        Assert.That(new[] { "docker:", "docker:../x", "docker:a b", "docker:-x", "docker:a/json?x" }.Where(ServiceNames.IsValid), Is.Empty);
        Assert.That(new[] { "docker:shop-api_1.x", "nginx", "getty@tty1", "MSSQL$A" }.All(ServiceNames.IsValid), Is.True);
    }

    [Test]
    public void A_container_that_is_replaced_quickly_is_no_problem()
    {
        var engine = new RuleEngine(new MonitorSettings { Services = ["docker:shop"] });
        var start = new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);
        Snapshot At(int seconds, ServiceState state) => new(start.AddSeconds(seconds), new MachineMetrics(1, 100, 50, [], 0, 0), [new ServiceStatus("docker:shop", state)], []);

        Assert.That(engine.Evaluate(At(0, ServiceState.NotFound)).Opened, Is.Empty);
        Assert.That(engine.Evaluate(At(15, ServiceState.Running)).Opened, Is.Empty);
        Assert.That(engine.Evaluate(At(30, ServiceState.Unhealthy)).Opened, Is.Empty);
        Assert.That(engine.Evaluate(At(60, ServiceState.Unhealthy)).Opened.Single().Title, Is.EqualTo("Container shop is unhealthy"));
    }
}
