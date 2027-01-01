using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Quibbon.Platform;

/// <summary>
/// Talks to the Docker engine of this server through its local socket. Whoever may use that socket has full rights on the server, so
/// only the helper does, and this class has only the few requests that the checks and actions need.
/// </summary>
public sealed class DockerClient(HttpClient http)
{
    private const string Socket = "/var/run/docker.sock";
    private const int MaxLog = 8 * 1024 * 1024;
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(15);

    /// <summary>Longer than the ten seconds that Docker gives a container to stop.</summary>
    private static readonly TimeSpan Slow = TimeSpan.FromMinutes(2);

    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (_, cancellation) =>
        {
            if (OperatingSystem.IsWindows())
            {
                var pipe = new NamedPipeClientStream(".", "docker_engine", PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(TimeSpan.FromSeconds(5), cancellation);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
            }

            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(Socket), cancellation);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    }) { BaseAddress = new Uri("http://docker/"), Timeout = Timeout.InfiniteTimeSpan };

    /// <returns>What Docker says about the container, or null when there is none with this name. It holds secrets, such as the environment.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<JsonNode?> InspectAsync(string container, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"containers/{Uri.EscapeDataString(container)}/json", Quick, cancellation);
        return status == HttpStatusCode.NotFound ? null : JsonNode.Parse(Successful(status, body));
    }

    /// <summary>Whether there is something to talk to, which is quicker than trying.</summary>
    public static bool IsHere => File.Exists(OperatingSystem.IsWindows() ? @"\\.\pipe\docker_engine" : Socket);

    /// <returns>The names of all containers, running or not.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, "containers/json?all=true", Quick, cancellation);
        return (JsonNode.Parse(Successful(status, body)) as JsonArray ?? []).Select(c => c?["Names"]?[0]?.ToString().TrimStart('/')).OfType<string>().ToList();
    }

    /// <returns>The running containers, in Docker's short form.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<JsonArray> ListAsync(CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, "containers/json", Quick, cancellation);
        return JsonNode.Parse(Successful(status, body)) as JsonArray ?? [];
    }

    // ---- The container of a restore test ----

    /// <param name="what">In Docker's own form.</param>
    /// <returns>Its id.</returns>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task<string> CreateAsync(string name, JsonObject what, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, $"containers/create?name={Uri.EscapeDataString(name)}", Slow, cancellation, what);
        return JsonNode.Parse(Successful(status, body))?["Id"]?.ToString() ?? throw new ProcessFailedException("Docker gave the container no id.");
    }

    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public Task StartAsync(string container, CancellationToken cancellation) => PostAsync(container, "start", cancellation);

    /// <summary>Removes a container, running or not, with what it wrote. It does no harm when there is none.</summary>
    /// <param name="volumes">Also its volumes that have no name.</param>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task RemoveAsync(string container, CancellationToken cancellation, bool volumes = true)
    {
        var (status, body) = await SendAsync(HttpMethod.Delete, $"containers/{Uri.EscapeDataString(container)}?force=true&v={(volumes ? "true" : "false")}", Slow, cancellation);
        if (status != HttpStatusCode.NotFound) Successful(status, body);
    }

    /// <returns>The ids of all containers with this label, running or not.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<IReadOnlyList<string>> LabelledAsync(string label, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"containers/json?all=true&filters={Uri.EscapeDataString(new JsonObject { ["label"] = new JsonArray(label) }.ToJsonString())}", Quick, cancellation);
        return (JsonNode.Parse(Successful(status, body)) as JsonArray ?? []).Select(c => c?["Id"]?.ToString()).OfType<string>().ToList();
    }

    /// <returns>The id of an image that is on this server, or null.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<string?> ImageAsync(string image, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"images/{Uri.EscapeDataString(image)}/json", Quick, cancellation);
        return status == HttpStatusCode.NotFound ? null : JsonNode.Parse(Successful(status, body))?["Id"]?.ToString();
    }

    // ---- Newer images ----

    /// <returns>What Docker says about an image on this server, or null.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<JsonNode?> ImageInfoAsync(string image, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"images/{Uri.EscapeDataString(image)}/json", Quick, cancellation);
        return status == HttpStatusCode.NotFound ? null : JsonNode.Parse(Successful(status, body));
    }

    /// <summary>Docker asks the publisher which image the name means now. Nothing is downloaded.</summary>
    /// <exception cref="ProcessFailedException">The publisher cannot be reached, does not know the image, or wants a login.</exception>
    public async Task<string> OfferedAsync(ImageName image, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"distribution/{Uri.EscapeDataString(image.ToString())}/json", TimeSpan.FromSeconds(30), cancellation);
        return JsonNode.Parse(Successful(status, body))?["Descriptor"]?["digest"]?.ToString() ?? throw new ProcessFailedException($"The publisher of {image} did not say which image that is.");
    }

    /// <summary>Downloads an image.</summary>
    /// <param name="tag">Or the digest of one exact image.</param>
    /// <exception cref="ProcessFailedException">That did not work.</exception>
    public async Task PullAsync(string repository, string tag, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, $"images/create?fromImage={Uri.EscapeDataString(repository)}&tag={Uri.EscapeDataString(tag)}", TimeSpan.FromMinutes(30), cancellation, keepsEnd: true);
        // Docker says "ok" before it begins, and what goes wrong afterwards is in the last line.
        var last = Encoding.UTF8.GetString(Successful(status, body)).Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(l => l.Contains("\"error\"", StringComparison.Ordinal));
        if (last is null) return;
        string? error = null;
        try
        {
            error = JsonNode.Parse(last)?["error"]?.ToString();
        }
        catch (System.Text.Json.JsonException)
        {
            // The line has to do.
        }

        throw new ProcessFailedException($"The image could not be downloaded: {Text.OneLine(error ?? last, 300)}");
    }

    /// <summary>Gives an image another name.</summary>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task TagAsync(string image, ImageName name, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, $"images/{Uri.EscapeDataString(image)}/tag?repo={Uri.EscapeDataString(name.Repository)}&tag={Uri.EscapeDataString(name.Tag)}", Quick, cancellation);
        Successful(status, body);
    }

    /// <summary>Takes this name off an image. An image without names that nothing uses is removed. It does no harm when there is none.</summary>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task RemoveImageAsync(string image, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Delete, $"images/{Uri.EscapeDataString(image)}", Slow, cancellation);
        if (status != HttpStatusCode.NotFound) Successful(status, body);
    }

    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public Task RenameAsync(string container, string name, CancellationToken cancellation) => PostAsync(container, $"rename?name={Uri.EscapeDataString(name)}", cancellation);

    /// <summary>When Docker starts the container again by itself.</summary>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task SetRestartAsync(string container, JsonNode policy, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, $"containers/{Uri.EscapeDataString(container)}/update", Quick, cancellation, new JsonObject { ["RestartPolicy"] = policy.DeepClone() });
        Successful(status, body);
    }

    /// <returns>How much the container wrote outside its volumes, in bytes.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<long> OwnSizeAsync(string container, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"containers/{Uri.EscapeDataString(container)}/json?size=true", TimeSpan.FromMinutes(1), cancellation);
        return JsonNode.Parse(Successful(status, body))?["SizeRw"]?.GetValue<long>() ?? 0;
    }

    /// <returns>The files and folders outside its volumes that the container made or changed.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<IReadOnlyList<string>> ChangedFilesAsync(string container, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"containers/{Uri.EscapeDataString(container)}/changes", TimeSpan.FromMinutes(1), cancellation);
        // 2 is a file that was deleted.
        return (JsonNode.Parse(Successful(status, body)) as JsonArray ?? []).Where(c => c?["Kind"]?.GetValue<int>() != 2).Select(c => c?["Path"]?.ToString()).OfType<string>().ToList();
    }

    /// <returns>The folder in which Docker keeps everything.</returns>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<string?> RootAsync(CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, "info", Quick, cancellation);
        return JsonNode.Parse(Successful(status, body))?["DockerRootDir"]?.ToString();
    }

    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public Task DisconnectAsync(string network, string container, CancellationToken cancellation) => NetworkAsync(network, "disconnect", new JsonObject { ["Container"] = container, ["Force"] = true }, cancellation);

    /// <param name="endpoint">How it was connected before, such as its aliases.</param>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public Task ConnectAsync(string network, string container, JsonNode? endpoint, CancellationToken cancellation) => NetworkAsync(network, "connect", new JsonObject { ["Container"] = container, ["EndpointConfig"] = endpoint }, cancellation);

    private async Task NetworkAsync(string network, string what, JsonObject body, CancellationToken cancellation)
    {
        var (status, answer) = await SendAsync(HttpMethod.Post, $"networks/{Uri.EscapeDataString(network)}/{what}", Slow, cancellation, body);
        Successful(status, answer);
    }

    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public Task RestartAsync(string container, CancellationToken cancellation) => PostAsync(container, "restart", cancellation);

    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public Task StopAsync(string container, CancellationToken cancellation) => PostAsync(container, "stop", cancellation);

    private async Task PostAsync(string container, string what, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, $"containers/{Uri.EscapeDataString(container)}/{what}", Slow, cancellation);
        // It was stopped already.
        if (status != HttpStatusCode.NotModified) Successful(status, body);
    }

    /// <summary>What the container uses now. Docker measures for a second or two.</summary>
    /// <exception cref="ProcessFailedException">Docker does not answer.</exception>
    public async Task<JsonNode?> StatsAsync(string container, CancellationToken cancellation)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, $"containers/{Uri.EscapeDataString(container)}/stats?stream=false", Quick, cancellation);
        return JsonNode.Parse(Successful(status, body));
    }

    /// <summary>Runs one program in the container, without a shell.</summary>
    /// <param name="user">The account in the container, or empty for its usual one.</param>
    /// <exception cref="ProcessFailedException">Docker refused, or the program did not finish in time. It then may still be running.</exception>
    public async Task<ProcessResult> RunAsync(string container, string user, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellation, IReadOnlyDictionary<string, string>? environment = null)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, $"containers/{Uri.EscapeDataString(container)}/exec", Quick, cancellation,
            new JsonObject { ["AttachStdout"] = true, ["AttachStderr"] = true, ["User"] = user, ["Cmd"] = new JsonArray([.. command.Select(c => JsonValue.Create(c))]), ["Env"] = new JsonArray([.. (environment ?? new Dictionary<string, string>()).Select(e => JsonValue.Create($"{e.Key}={e.Value}"))]) });
        var id = JsonNode.Parse(Successful(status, body))?["Id"]?.ToString();
        (status, body) = await SendAsync(HttpMethod.Post, $"exec/{id}/start", timeout, cancellation, new JsonObject { ["Detach"] = false, ["Tty"] = false });
        var output = Unframe(Successful(status, body)).Trim();
        (status, body) = await SendAsync(HttpMethod.Get, $"exec/{id}/json", Quick, cancellation);
        return new ProcessResult(JsonNode.Parse(Successful(status, body))?["ExitCode"]?.GetValue<int>() ?? -1, output, "");
    }

    /// <summary>The last lines that the container wrote to its output.</summary>
    /// <exception cref="ProcessFailedException">Docker does not answer, or there is no such container.</exception>
    public async Task<string[]> LogAsync(string container, int lines, CancellationToken cancellation)
    {
        var info = await InspectAsync(container, cancellation) ?? throw new ProcessFailedException($"There is no container {container}.");
        var (status, body) = await SendAsync(HttpMethod.Get, string.Create(CultureInfo.InvariantCulture, $"containers/{Uri.EscapeDataString(container)}/logs?stdout=1&stderr=1&tail={lines}"), Quick, cancellation);
        Successful(status, body);
        var text = info["Config"]?["Tty"]?.GetValue<bool>() == true ? Encoding.UTF8.GetString(body) : Unframe(body);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
    }

    /// <summary>Without a terminal, Docker sends pieces of output and errors, each after a header of 8 bytes whose last 4 are the length.</summary>
    internal static string Unframe(ReadOnlySpan<byte> data)
    {
        using var text = new MemoryStream();
        while (data.Length >= 8)
        {
            var length = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data[4..]), (uint)(data.Length - 8));
            text.Write(data.Slice(8, length));
            data = data[(8 + length)..];
        }

        return Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length);
    }

    private static byte[] Successful(HttpStatusCode status, byte[] body)
    {
        // Some versions answer the start of a program this way, and then send its output as usual.
        if ((int)status is >= 200 and < 300 || status == HttpStatusCode.SwitchingProtocols) return body;
        string? message = null;
        try
        {
            message = JsonNode.Parse(body)?["message"]?.ToString();
        }
        catch (System.Text.Json.JsonException)
        {
            // The status has to do.
        }

        throw new ProcessFailedException($"Docker answered with status {(int)status}: {message}");
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> SendAsync(HttpMethod method, string path, TimeSpan timeout, CancellationToken cancellation, JsonObject? content = null, bool keepsEnd = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (content is not null) request.Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var body = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((keepsEnd || body.Length < MaxLog) && (read = await stream.ReadAsync(buffer, limit.Token)) > 0)
            {
                // Only the end of a long report matters, but it has to be read until then.
                if (body.Length >= MaxLog) body.SetLength(0);
                body.Write(buffer, 0, read);
            }

            return (response.StatusCode, body.ToArray());
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException)
        {
            throw new ProcessFailedException($"Docker cannot be reached: {e.InnerException?.Message ?? e.Message}");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ProcessFailedException($"Docker did not answer within {timeout.TotalSeconds:0} seconds.");
        }
    }
}

/// <summary>Treats containers as services, so that rules, checks and the restart action work for them too.</summary>
public sealed class DockerContainers(DockerClient docker) : IServiceManager
{
    private const int LogLines = 60;
    private static readonly TimeSpan HealthWait = TimeSpan.FromSeconds(90);

    public async Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation) => State(await docker.InspectAsync(ServiceNames.Plain(service), cancellation));

    internal static ServiceState State(JsonNode? container)
    {
        if (container is null) return ServiceState.NotFound;
        return container["State"]?["Status"]?.ToString() switch
        {
            "running" => container["State"]?["Health"]?["Status"]?.ToString() == "unhealthy" ? ServiceState.Unhealthy : ServiceState.Running,
            // Docker shows "restarting" while it waits before it starts a crashed container again.
            "exited" or "dead" or "paused" or "created" or "restarting" => ServiceState.Stopped,
            "removing" => ServiceState.Changing,
            _ => ServiceState.Unknown,
        };
    }

    public async Task<string> DescribeAsync(string service, CancellationToken cancellation)
    {
        var name = ServiceNames.Plain(service);
        if (await docker.InspectAsync(name, cancellation) is not { } container) return $"There is no container {name}.";
        var log = await docker.LogAsync(name, LogLines, cancellation);
        return $"{Describe(name, container)}\n\nLog:\n{string.Join('\n', log.Select(l => Text.Truncate(l, 500)))}";
    }

    /// <summary>Only what helps to find a cause. The environment and the command line often hold passwords.</summary>
    internal static string Describe(string name, JsonNode container)
    {
        var state = container["State"];
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Container: {name}").AppendLine(CultureInfo.InvariantCulture, $"Image: {container["Config"]?["Image"]}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Status: {state?["Status"]}, started {state?["StartedAt"]}, last finished {state?["FinishedAt"]}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Last exit code: {state?["ExitCode"]}{(state?["OOMKilled"]?.GetValue<bool>() == true ? ", killed because it ran out of memory" : "")} {state?["Error"]}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Restarts by Docker: {container["RestartCount"]}, restart policy: {container["HostConfig"]?["RestartPolicy"]?["Name"]}");
        if (container["HostConfig"]?["Memory"]?.GetValue<long>() is > 0 and var memory) text.AppendLine(CultureInfo.InvariantCulture, $"Memory limit: {Text.Size(memory)}");
        if (state?["Health"] is { } health)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Health: {health["Status"]}, failed checks in a row: {health["FailingStreak"]}");
            if (health["Log"] is JsonArray { Count: > 0 } checks) text.AppendLine(CultureInfo.InvariantCulture, $"Last health check: exit code {checks[^1]?["ExitCode"]}, {Text.OneLine(checks[^1]?["Output"]?.ToString() ?? "", 500)}");
        }

        return text.ToString().Trim();
    }

    public Task StopAsync(string service, CancellationToken cancellation) => docker.StopAsync(ServiceNames.Plain(service), cancellation);

    public async Task RestartAsync(string service, CancellationToken cancellation)
    {
        var name = ServiceNames.Plain(service);
        await docker.RestartAsync(name, cancellation);

        // A container that crashes right after starting is not a success, and one with a health check has to pass it.
        await Task.Delay(TimeSpan.FromSeconds(3), cancellation);
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var container = await docker.InspectAsync(name, cancellation);
            var state = State(container);
            if (state != ServiceState.Running) throw new ProcessFailedException($"The container {name} was restarted but is now {state}.");
            if (container!["State"]?["Health"]?["Status"]?.ToString() != "starting") return;
            if (TimeProvider.System.GetElapsedTime(started) > HealthWait) throw new ProcessFailedException($"The container {name} was restarted, but its health check has not passed yet.");
            await Task.Delay(TimeSpan.FromSeconds(3), cancellation);
        }
    }
}

/// <summary>Sends names with <c>docker:</c> to the containers and the others to the operating system.</summary>
public sealed class ServicesAndContainers(IServiceManager system, IServiceManager containers) : IServiceManager
{
    public Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation) => For(service).GetStateAsync(service, cancellation);
    public Task<string> DescribeAsync(string service, CancellationToken cancellation) => For(service).DescribeAsync(service, cancellation);
    public Task RestartAsync(string service, CancellationToken cancellation) => For(service).RestartAsync(service, cancellation);
    public Task StopAsync(string service, CancellationToken cancellation) => For(service).StopAsync(service, cancellation);

    private IServiceManager For(string service) => ServiceNames.IsContainer(service) ? containers : system;
}

/// <summary>Reads the end of a log that the settings name: a file, the newest one of several with a <c>*</c> in the name, the log of a website with <c>iis:</c>, or with <c>docker:</c> the output of a container.</summary>
public sealed class LogReader(DockerClient docker)
{
    private const int TailBytes = 2 * 1024 * 1024;
    private const int ContainerLines = 5000;

    public async Task<string[]> ReadAsync(string path, CancellationToken cancellation) =>
        ServiceNames.IsContainer(path) ? await docker.LogAsync(ServiceNames.Plain(path), ContainerLines, cancellation) : ReadFiles(Iis.IsLog(path) ? Iis.LogPattern(path) : path);

    /// <summary>A web server that begins a new file each day has just a few lines in it after midnight, so the one before is read too.</summary>
    internal static string[] ReadFiles(string path)
    {
        if (!Path.GetFileName(path).Contains('*', StringComparison.Ordinal)) return ReadTail(path);
        var folder = new DirectoryInfo(Path.GetDirectoryName(path)!);
        // A website without visitors yet has no folder.
        return !folder.Exists ? [] : [.. folder.GetFiles(Path.GetFileName(path)).OrderByDescending(f => f.LastWriteTimeUtc).Take(2).Reverse().SelectMany(f => ReadTail(f.FullName))];
    }

    /// <summary>The lines in the last part of a file that may still be written to.</summary>
    internal static string[] ReadTail(string path)
    {
        using var file = TrustedFile.Open(path, FileAccess.Read);
        var skip = Math.Max(0, file.Length - TailBytes);
        var fields = W3cFields(file);
        file.Seek(skip, SeekOrigin.Begin);
        using var reader = new StreamReader(file);
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'));
        if (skip > 0) lines = lines.Skip(1);
        return (fields is null ? lines : W3cLog.ToCombined(lines, fields)).ToArray();
    }

    /// <returns>The names of the columns, when the file is a log as IIS writes it.</returns>
    private static string? W3cFields(FileStream file)
    {
        var start = new byte[4096];
        var length = file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        return start[0] != '#' ? null : System.Text.Encoding.UTF8.GetString(start, 0, length).Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(W3cLog.IsHeader);
    }
}
