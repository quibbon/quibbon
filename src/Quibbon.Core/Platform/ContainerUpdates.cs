using System.Globalization;
using System.Text.Json.Nodes;
using Quibbon.Probes;

namespace Quibbon.Platform;

/// <summary>The name of an image as the container was started with, such as <c>ghcr.io/shop/web:2</c>.</summary>
/// <param name="Tag">What the publisher moves to every newer version.</param>
public sealed record ImageName(string Repository, string Tag)
{
    /// <returns>Null when it can never become newer: it names one exact version, or no name at all.</returns>
    public static ImageName? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Contains('@', StringComparison.Ordinal) || text.StartsWith("sha256:", StringComparison.Ordinal)) return null;
        var colon = text.LastIndexOf(':');
        return colon > text.LastIndexOf('/') ? new ImageName(text[..colon], text[(colon + 1)..]) : new ImageName(text, "latest");
    }

    public override string ToString() => $"{Repository}:{Tag}";
}

/// <summary>
/// Puts a container with a newer image in the place of the old one, with the same settings, and the other way round. Docker cannot change
/// the image of a container, so there is a new one each time. The old one is only removed when the new one works.
/// </summary>
public sealed class ContainerUpdates(DockerClient docker)
{
    /// <summary>Marks the container that an update made, with the id of the update.</summary>
    internal const string UpdateLabel = "quibbon.update";

    /// <summary>After an update was undone: the image that nobody wants to hear of again.</summary>
    internal const string RefusedLabel = "quibbon.refused-image";

    /// <summary>Images that are needed for the way back get a name here, so that Docker does not clean them up.</summary>
    internal const string Kept = "quibbon-before";

    /// <summary>Before version 0.46.0, Quibbon was called Guardkeep. What it wrote then still counts.</summary>
    private const string Former = "guardkeep";

    private const string ComposeImageLabel = "com.docker.compose.image";

    /// <summary>What an image brings along. Only what differs from it was set for the container, and a newer image may bring something else.</summary>
    private static readonly string[] FromImage = ["User", "WorkingDir", "Healthcheck", "StopSignal", "Shell"];

    /// <summary>How long a container has to run before it counts as started.</summary>
    internal TimeSpan Settles { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan HealthWait { get; init; } = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    /// <summary>What <see cref="UpdateAsync"/> and the way back need.</summary>
    /// <param name="container">What Docker says about it.</param>
    /// <param name="image">What Docker says about the image that it runs with.</param>
    public static Dictionary<string, string> Remember(JsonNode container, JsonNode image, ImageName name, string digest)
    {
        var (body, networks) = BodyOf(container, image);
        return new()
        {
            ["old"] = container["Id"]!.ToString(), ["oldImage"] = container["Image"]!.ToString(), ["image"] = name.ToString(), ["digest"] = digest,
            ["body"] = body.ToJsonString(), ["networks"] = networks.ToJsonString(), ["restart"] = (container["HostConfig"]?["RestartPolicy"] ?? new JsonObject { ["Name"] = "no" }).ToJsonString(),
        };
    }

    /// <summary>The settings of a container in the form that makes another one like it, and the networks to join after the first.</summary>
    internal static (JsonObject Body, JsonObject Networks) BodyOf(JsonNode container, JsonNode image)
    {
        var body = container["Config"]!.DeepClone().AsObject();
        var host = container["HostConfig"]!.DeepClone().AsObject();
        var defaults = image["Config"];
        foreach (var name in FromImage)
            if (JsonNode.DeepEquals(body[name], defaults?[name])) body.Remove(name);
        // The command belongs to the entrypoint, so one does not go without the other.
        if (JsonNode.DeepEquals(body["Entrypoint"], defaults?["Entrypoint"]))
        {
            body.Remove("Entrypoint");
            if (JsonNode.DeepEquals(body["Cmd"], defaults?["Cmd"])) body.Remove("Cmd");
        }

        var given = (defaults?["Env"] as JsonArray ?? []).Select(e => e!.ToString()).ToHashSet(StringComparer.Ordinal);
        body["Env"] = new JsonArray([.. (body["Env"] as JsonArray ?? []).Select(e => e!.ToString()).Where(e => !given.Contains(e)).Select(e => JsonValue.Create(e))]);
        foreach (var name in (string[])["Labels", "ExposedPorts", "Volumes"])
        {
            if (body[name] is not JsonObject values) continue;
            foreach (var (key, value) in values.ToList())
                if (key.StartsWith("quibbon.", StringComparison.Ordinal) || key.StartsWith($"{Former}.", StringComparison.Ordinal) || defaults?[name] is JsonObject known && known.TryGetPropertyValue(key, out var same) && JsonNode.DeepEquals(value, same)) values.Remove(key);
        }

        // Older versions of Docker have it in both places.
        body.Remove("MacAddress");
        var mode = host["NetworkMode"]?.ToString() ?? "";
        var ownNetwork = mode != "host" && !mode.StartsWith("container:", StringComparison.Ordinal);
        // Without a name of its own, a container is named after its id, and with the network of another it has that one's.
        if (!ownNetwork || container["Id"]!.ToString().StartsWith(body["Hostname"]?.ToString() is { Length: > 0 } hostName ? hostName : "?", StringComparison.Ordinal))
        {
            body.Remove("Hostname");
            body.Remove("Domainname");
        }

        KeepVolumes(container, host);
        // Docker tells "/db:/shop/database", and wants "db:database".
        if (host["Links"] is JsonArray links)
            host["Links"] = new JsonArray([.. links.Select(l => l!.ToString().Split(':')).Select(l => JsonValue.Create($"{l[0].TrimStart('/')}:{l[^1].Split('/')[^1]}"))]);

        var networks = new JsonObject();
        if (ownNetwork)
        {
            foreach (var (name, endpoint) in container["NetworkSettings"]?["Networks"]?.AsObject() ?? [])
            {
                var aliases = (endpoint?["Aliases"] as JsonArray ?? []).Select(a => a!.ToString()).Where(a => !container["Id"]!.ToString().StartsWith(a, StringComparison.Ordinal)).ToList();
                networks[name] = new JsonObject
                {
                    ["IPAMConfig"] = endpoint?["IPAMConfig"]?.DeepClone(), ["Links"] = endpoint?["Links"]?.DeepClone(), ["DriverOpts"] = endpoint?["DriverOpts"]?.DeepClone(),
                    ["Aliases"] = aliases.Count == 0 ? null : new JsonArray([.. aliases.Select(a => JsonValue.Create(a))]),
                };
            }

            // Not every version of Docker takes more than one at the start.
            if (networks.Select(n => n.Key).OrderBy(n => n != mode).FirstOrDefault() is { } first)
            {
                var endpoint = networks[first];
                networks.Remove(first);
                body["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = new JsonObject { [first] = endpoint } };
            }
        }

        body["HostConfig"] = host;
        return (body, networks);
    }

    /// <summary>Volumes without a name would be made anew, and empty. So the ones that are there are named.</summary>
    private static void KeepVolumes(JsonNode container, JsonObject host)
    {
        var binds = host["Binds"] as JsonArray ?? [];
        var mounts = host["Mounts"] as JsonArray ?? [];
        foreach (var volume in (container["Mounts"] as JsonArray ?? []).Where(m => m?["Type"]?.ToString() == "volume"))
        {
            var (name, target) = (volume!["Name"]!.ToString(), volume["Destination"]!.ToString());
            if (binds.Any(b => b!.ToString().Split(':') is { Length: > 1 } parts && parts[1] == target)) continue;
            if (mounts.FirstOrDefault(m => m?["Target"]?.ToString() == target) is { } mount) mount["Source"] = name;
            else binds.Add((JsonNode)JsonValue.Create($"{name}:{target}{(volume["RW"]?.GetValue<bool>() == false ? ":ro" : "")}"));
        }

        if (binds.Parent is null && binds.Count > 0) host["Binds"] = binds;
    }

    /// <exception cref="ProcessFailedException">It did not work. <see cref="PutBackAsync"/> then brings back what was there.</exception>
    public async Task UpdateAsync(string name, string id, IReadOnlyDictionary<string, string> data, CancellationToken cancellation)
    {
        var image = ImageName.Parse(data["image"])!;
        await docker.TagAsync(data["oldImage"], new ImageName(Kept, id), cancellation);
        // Exactly the image that was approved, although the name may point to yet another one by now.
        var exact = $"{image.Repository}@{data["digest"]}";
        await docker.PullAsync(image.Repository, data["digest"], cancellation);
        await docker.TagAsync(exact, image, cancellation);
        await ReplaceAsync(name, id, data, (UpdateLabel, id), cancellation);
    }

    /// <summary>Back to the image from before the update.</summary>
    /// <exception cref="ProcessFailedException">It did not work, and the container of now is still there.</exception>
    public async Task UndoAsync(string name, string id, IReadOnlyDictionary<string, string> data, CancellationToken cancellation)
    {
        var before = await KeptAsync(id, cancellation) ?? throw new ProcessFailedException("The image from before is no longer on this server.");
        var updated = await docker.InspectAsync(name, cancellation);
        var image = ImageName.Parse(data["image"])!;
        await docker.TagAsync(before, image, cancellation);
        try
        {
            await ReplaceAsync(name, id, data, (RefusedLabel, data["digest"]), cancellation);
        }
        catch (Exception e) when (e is ProcessFailedException or OperationCanceledException)
        {
            await PutBackAsync(name, id, data, CancellationToken.None);
            if (updated?["Image"]?.ToString() is { } now) await docker.TagAsync(now, image, CancellationToken.None);
            throw;
        }

        await ForgetAsync(id, cancellation);
    }

    /// <summary>The way back is not needed any more.</summary>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task ForgetAsync(string id, CancellationToken cancellation) => await docker.RemoveImageAsync(await KeptAsync(id, cancellation) ?? $"{Kept}:{id}", cancellation);

    private async Task<string?> KeptAsync(string id, CancellationToken cancellation)
    {
        foreach (var name in (string[])[Kept, $"{Former}-before"])
            if (await docker.ImageAsync($"{name}:{id}", cancellation) is not null) return $"{name}:{id}";
        return null;
    }

    /// <returns>What this label says on a container, also when it has the name from before.</returns>
    internal static string? Read(JsonNode? labels, string label) => (labels?[label] ?? labels?[$"{Former}{label[label.IndexOf('.', StringComparison.Ordinal)..]}"])?.ToString();

    /// <summary>Whether something was interrupted between the first and the last step.</summary>
    public async Task<bool> IsHalfDoneAsync(string name, string id, CancellationToken cancellation) =>
        await docker.InspectAsync(Next(name, id), cancellation) is not null || await docker.InspectAsync(Before(name, id), cancellation) is not null;

    /// <summary>Whether the container is still the one that the update made. Somebody may have replaced it since.</summary>
    public async Task<bool> IsMadeByAsync(string name, string id, CancellationToken cancellation) => Read((await docker.InspectAsync(name, cancellation))?["Config"]?["Labels"], UpdateLabel) == id;

    private static string Next(string name, string id) => $"{name}-next-{id}";
    private static string Before(string name, string id) => $"{name}-before-{id}";

    private async Task ReplaceAsync(string name, string id, IReadOnlyDictionary<string, string> data, (string Key, string Value) label, CancellationToken cancellation)
    {
        var body = JsonNode.Parse(data["body"])!.AsObject();
        body["Image"] = data["image"];
        if (body["Labels"] is not JsonObject labels) body["Labels"] = labels = [];
        labels[label.Key] = label.Value;
        // Otherwise the next "docker compose up" would find that the image is another one, and replace the container once more.
        if (labels.ContainsKey(ComposeImageLabel) && await docker.ImageAsync(data["image"], cancellation) is { } now) labels[ComposeImageLabel] = now;

        // Whatever Docker does not like shows here, while the old one still runs.
        var next = await docker.CreateAsync(Next(name, id), body, cancellation);
        foreach (var (network, endpoint) in JsonNode.Parse(data["networks"])!.AsObject()) await docker.ConnectAsync(network, next, endpoint?.DeepClone(), cancellation);

        await docker.StopAsync(name, cancellation);
        // Two of them must never run on the same data, not even after a restart of Docker.
        await docker.SetRestartAsync(name, new JsonObject { ["Name"] = "no" }, cancellation);
        await docker.RenameAsync(name, Before(name, id), cancellation);
        await docker.RenameAsync(next, name, cancellation);
        await docker.StartAsync(name, cancellation);
        await WorksAsync(name, cancellation);
        await docker.RemoveAsync(Before(name, id), cancellation, volumes: false);
    }

    /// <summary>After something went wrong: the container from before gets its name back and runs again. It does no harm when all is in place.</summary>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task PutBackAsync(string name, string id, IReadOnlyDictionary<string, string> data, CancellationToken cancellation)
    {
        await docker.RemoveAsync(Next(name, id), cancellation, volumes: false);
        if (await docker.InspectAsync(Before(name, id), cancellation) is not null)
        {
            await docker.RemoveAsync(name, cancellation, volumes: false);
            await docker.RenameAsync(Before(name, id), name, cancellation);
        }

        if (await docker.InspectAsync(name, cancellation) is not { } container) return;
        await docker.SetRestartAsync(name, JsonNode.Parse(data["restart"])!, cancellation);
        if (container["State"]?["Running"]?.GetValue<bool>() != true) await docker.StartAsync(name, cancellation);
    }

    /// <summary>The same, and the name of the image means the old one again.</summary>
    /// <exception cref="ProcessFailedException">Docker refused.</exception>
    public async Task PutBackUpdateAsync(string name, string id, IReadOnlyDictionary<string, string> data, CancellationToken cancellation)
    {
        await PutBackAsync(name, id, data, cancellation);
        await docker.TagAsync(data["oldImage"], ImageName.Parse(data["image"])!, cancellation);
        await ForgetAsync(id, cancellation);
    }

    private async Task WorksAsync(string name, CancellationToken cancellation)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var container = await docker.InspectAsync(name, cancellation);
            var passed = TimeProvider.System.GetElapsedTime(started);
            var health = container?["State"]?["Health"]?["Status"]?.ToString();
            if (container?["State"]?["Status"]?.ToString() != "running" || container["RestartCount"]?.GetValue<long>() > 0) throw await FailedAsync(name, "The new container does not keep running.", cancellation);
            if (health == "unhealthy") throw await FailedAsync(name, "The new container does not pass its health check.", cancellation);
            if (passed >= Settles && health is null or "none" or "healthy") return;
            if (passed > HealthWait) throw await FailedAsync(name, string.Create(CultureInfo.InvariantCulture, $"The new container did not pass its health check within {HealthWait.TotalMinutes:0} minutes."), cancellation);
            await Task.Delay(Pause < Settles ? Pause : Settles, cancellation);
        }
    }

    private async Task<ProcessFailedException> FailedAsync(string name, string what, CancellationToken cancellation)
    {
        var log = "";
        try
        {
            log = Redactor.Redact(string.Join('\n', (await docker.LogAsync(name, 5, cancellation)).Select(l => Text.Truncate(l, 300))));
        }
        catch (ProcessFailedException)
        {
            // Then without it.
        }

        return new ProcessFailedException($"{what}{(log.Length > 0 ? $" Its last lines:\n{log}" : "")}");
    }
}
