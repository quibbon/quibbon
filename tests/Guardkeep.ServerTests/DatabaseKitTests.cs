using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Guardkeep.Kits;
using Guardkeep.Platform;

// Another namespace, so that these tests do not wait for the server of the others.
namespace Guardkeep.ApplicationTests;

/// <summary>Whether the real databases, old and new, understand what the kits ask them.</summary>
public class DatabaseKitTests
{
    private const string Password = "only-for-this-test";

    [OneTimeSetUp]
    public void NeedsDocker()
    {
        if (TestcontainersSettings.OS.DockerEndpointAuthConfig is null) Assert.Ignore("These tests need Docker.");
    }

    [TestCase("postgres", "postgres:18-alpine", "POSTGRES_PASSWORD")]
    [TestCase("postgres", "postgres:14-alpine", "POSTGRES_PASSWORD")]
    [TestCase("mysql", "mysql:9", "MYSQL_ROOT_PASSWORD")]
    [TestCase("mysql", "mysql:8.0", "MYSQL_ROOT_PASSWORD")]
    [TestCase("mariadb", "mariadb:12", "MARIADB_ROOT_PASSWORD")]
    [TestCase("mariadb", "mariadb:10.6", "MYSQL_ROOT_PASSWORD")]
    [TestCase("redis", "redis:8-alpine", "REDIS_PASSWORD", "redis-server", "--requirepass", Password)]
    [TestCase("redis", "redis:6.2-alpine", "REDIS_PASSWORD", "redis-server", "--requirepass", Password)]
    [TestCase("redis", "valkey/valkey:9-alpine", "VALKEY_PASSWORD", "valkey-server", "--requirepass", Password)]
    public async Task Every_question_of_a_kit_has_an_answer(string name, string image, string variable, params string[] command)
    {
        var kit = KitFiles.BuiltIn.First(k => k.Name == name);
        Assert.That(kit.Find.Images, Does.Contain(image.Split('/')[^1].Split(':')[0]));
        var place = new KitPlace(new KitUse { Kit = name, Name = "db", In = "docker:db" }, kit);
        var environment = KitRunner.EnvironmentOf(place, new JsonObject { ["Config"] = new JsonObject { ["Env"] = new JsonArray($"{variable}={Password}") } });
        await using var database = new ContainerBuilder(image).WithEnvironment(variable, Password).WithCommand(command).Build();
        await database.StartAsync();

        // As Guardkeep does it: with the password in the environment of the program.
        async Task<ProcessResult> AskAsync(IReadOnlyList<string> run)
        {
            var result = await database.ExecAsync(["env", .. environment.Select(e => $"{e.Key}={e.Value}"), .. run]);
            return new ProcessResult((int)(result.ExitCode ?? -1), (result.Stdout + result.Stderr).Trim(), "");
        }

        await UntilReadyAsync(async () => await AskAsync(place.Fill(kit.Monitors[0].Run)));
        var runner = new KitRunner(new ProcessRunner(), new DockerClient(new HttpClient()));
        Assert.Multiple(async () =>
        {
            foreach (var monitor in kit.Monitors)
            {
                var answer = await AskAsync(place.Fill(monitor.Run));
                Assert.That(answer.Output, Does.Match(@"^\d+(\.\d+)?$"), monitor.Name);
                Assert.That(new KitWatch(place, monitor, runner).Judge(answer).Findings, Is.Empty, monitor.Name);
            }

            foreach (var check in kit.Checks) Assert.That((await AskAsync(place.Fill(check.Run))) is { ExitCode: 0 } fine && !fine.Output.Contains("ERR", StringComparison.Ordinal), check.Name);
        });

        if (kit.Actions.FirstOrDefault(a => a.Name == "end_query") is not { } action) return;
        var sleep = name == "postgres" ? "select pg_sleep(300)" : "select sleep(300)";
        var client = kit.Checks[0].Run.ToList();
        client[^1] = sleep;
        var sleeping = AskAsync(place.Fill(client));
        string? id = null;
        await UntilAsync(async () => (id = (await AskAsync(place.Fill(kit.Checks.First(c => c.Name == "queries").Run))).Output.Split('\n').FirstOrDefault(l => l.Contains(sleep, StringComparison.Ordinal))?.Split('|', '\t')[0]) is not null);
        var ended = await AskAsync(place.Fill(action.Run, new Dictionary<string, string> { [action.Parameters[0].Name] = id! }));
        Assert.That(ended.ExitCode, Is.Zero, ended.Output);
        Assert.That(ended.Output, Does.Match(action.Expect));
        Assert.That((await sleeping.WaitAsync(TimeSpan.FromSeconds(30))).ExitCode, Is.Not.Zero);
    }

    /// <summary>Some images start the database, set it up and start it again.</summary>
    private static async Task UntilReadyAsync(Func<Task<ProcessResult>> ask)
    {
        var inARow = 0;
        await UntilAsync(async () => (inARow = (await ask()) is { ExitCode: 0 } answer && answer.Output.Length > 0 && char.IsDigit(answer.Output[0]) ? inARow + 1 : 0) >= 5);
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; !await condition(); i++)
        {
            if (i > 120) Assert.Fail("It did not happen within two minutes.");
            await Task.Delay(1000);
        }
    }
}
