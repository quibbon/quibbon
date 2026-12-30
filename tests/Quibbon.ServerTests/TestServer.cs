using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;

namespace Quibbon.ServerTests;

/// <summary>
/// One Linux server for all tests: a container with systemd and a Docker of its own, on which the real package is installed with its
/// real installer. Quibbon never sees the Docker of the computer that runs the tests.
/// </summary>
[SetUpFixture]
public sealed class TestServer
{
    private static IContainer? _server;
    private static string _package = "";

    /// <summary>Where the server waits for the call of a hub.</summary>
    private const int HubPort = 5089;

    /// <summary>The same port, as this computer reaches it.</summary>
    public static string HubAddress => $"{_server!.Hostname}:{_server.GetMappedPublicPort(HubPort)}";

    private static string Repository([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        if (TestcontainersSettings.OS.DockerEndpointAuthConfig is null) Assert.Ignore("These tests need Docker.");

        // Beside the packages in publish, so that none of those is replaced.
        _package = Directory.CreateTempSubdirectory("quibbon-package-").FullName;
        Assert.That(await RunAsync("dotnet", "publish", Path.Combine(Repository(), "src", "Quibbon"), "-r", "linux-x64", "-c", "Release", $"-p:PackageFolder={_package.Replace('\\', '/')}/", "-p:PackageName=quibbon"), Is.True, "The package could not be built.");

        var image = new ImageFromDockerfileBuilder().WithName("quibbon-test-server:latest").WithDockerfileDirectory(Path.Combine(Repository(), "tests", "Quibbon.ServerTests", "server")).WithDockerfile("Dockerfile").WithCleanUp(false).Build();
        await image.CreateAsync();
        _image = image;
        _server = NewServer().WithPortBinding(HubPort, assignRandomHostPort: true).Build();
        await _server.StartAsync();
        await _server.CopyAsync(new DirectoryInfo(Path.Combine(_package, "quibbon")), "/root/quibbon/");
        await ShellAsync("sed -i 's/\\r$//' /root/*.sh /root/*.py && sh /root/prepare.sh");
        await KnownAsync();
    }

    private static IImage? _image;

    private static ContainerBuilder NewServer() => new ContainerBuilder(_image!)
            .WithPrivileged(true)
            .WithTmpfsMount("/run").WithTmpfsMount("/tmp")
            // Docker cannot keep its layers on top of the layers of another Docker.
            .WithTmpfsMount("/var/lib/docker").WithTmpfsMount("/var/lib/containerd")
            .WithCreateParameterModifier(p => p.HostConfig!.CgroupnsMode = "private")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("systemctl", "is-active", "docker"));

    /// <summary>One more machine, with the package in /root/quibbon and nothing installed.</summary>
    public static async Task<IContainer> StartEmptyAsync()
    {
        var machine = NewServer().Build();
        await machine.StartAsync();
        await machine.CopyAsync(new DirectoryInfo(Path.Combine(_package, "quibbon")), "/root/quibbon/");
        await OnAsync(machine, "sed -i 's/\\r$//' /root/quibbon/*.sh");
        return machine;
    }

    /// <summary>Waits until Quibbon has looked at everything once, which it does again after each restart.</summary>
    public static Task KnownAsync() => UntilAsync(async () => (await StateAsync())["now"]?["watches"]?.AsArray().All(w => (bool)w!["isKnown"]!) == true,
        async () => $"Not known: {string.Join(", ", (await StateAsync())["now"]?["watches"]?.AsArray().Where(w => !(bool)w!["isKnown"]!).Select(w => w!.ToJsonString()) ?? ["everything"])}");

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        if (_server is not null)
        {
            if (TestContext.CurrentContext.Result.FailCount > 0) await TestContext.Progress.WriteLineAsync((await _server.ExecAsync(["journalctl", "-u", "quibbon*", "-n", "300", "--no-pager", "-o", "cat"])).Stdout);
            await _server.DisposeAsync();
        }

        if (_package.Length > 0) Directory.Delete(_package, recursive: true);
    }

    /// <returns>What the command wrote. It fails the test when the command fails.</returns>
    public static Task<string> ShellAsync(string command) => OnAsync(_server!, command);

    /// <summary>The same on another machine.</summary>
    public static async Task<string> OnAsync(IContainer machine, string command)
    {
        // On Windows, git may check this code out with line endings that a shell on Linux takes as a part of the last word.
        var result = await machine.ExecAsync(["sh", "-c", command.ReplaceLineEndings("\n")]);
        Assert.That(result.ExitCode, Is.Zero, $"{command}\n{result.Stdout}\n{result.Stderr}");
        return result.Stdout.Trim();
    }

    /// <summary>What the dashboard shows.</summary>
    public static async Task<JsonNode> StateAsync() => JsonNode.Parse(await ShellAsync("python3 /root/drive.py state"))!;

    /// <summary>Has the stand-in for the LLM ask for a check and propose an action, and approves it.</summary>
    /// <returns>The incident.</returns>
    public static async Task<JsonNode> AskAsync(string question)
    {
        var result = await _server!.ExecAsync(["python3", "/root/drive.py", question]);
        Assert.That(result.ExitCode, Is.Zero, result.Stderr);
        return JsonNode.Parse(result.Stdout)!;
    }

    /// <param name="seen">Says what was there instead, when it does not happen.</param>
    public static async Task UntilAsync(Func<Task<bool>> condition, Func<Task<string>>? seen = null)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > TimeSpan.FromMinutes(2)) Assert.Fail($"It did not happen within two minutes. {(seen is null ? "" : await seen())}");
            await Task.Delay(1000);
        }
    }

    private static async Task<bool> RunAsync(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) await TestContext.Progress.WriteLineAsync(output);
        return process.ExitCode == 0;
    }
}
