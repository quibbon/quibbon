using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Quibbon.Platform;
using Quibbon.Security;

namespace Quibbon.Actions;

/// <summary>Gives a container the image that its publisher offers now under the same name. If the new one does not work, the old one comes back by itself, and otherwise a person can bring it back later.</summary>
public sealed partial class UpdateContainerAction(Settings settings, DockerClient docker, ServerChanges changes) : IServerAction
{
    public const string ActionName = "update_container", Container = "container";

    /// <summary>More than a program leaves behind when its data has a place of its own.</summary>
    private const long MostOwnData = 100L << 20;

    public string Name => ActionName;
    public string Description => "Updates a container to the newest image of the same name and tag. Its settings and volumes stay. If the new one does not work, the old one comes back.";
    public bool IsOffered => Choices(settings).Count > 0;
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new(Container, "The container", Choices(settings))];

    private static IReadOnlyList<string> Choices(Settings settings) => settings.Monitor.Services.Where(ServiceNames.IsContainer).Select(ServiceNames.Plain).ToList();

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var name = arguments[Container];
        if (await docker.InspectAsync(name, cancellation) is not { } container) throw new RejectedException($"There is no container {name}.");
        if (container["State"]?["Running"]?.GetValue<bool>() != true) throw new RejectedException($"{name} does not run, so nobody would see whether an update works.");
        if (ImageName.Parse(container["Config"]?["Image"]?.ToString()) is not { } image) throw new RejectedException($"{name} was started with one exact image, so there is no newer one of the same name.");
        await RefuseSpecialAsync(name, container, cancellation);
        if (await docker.ImageInfoAsync(container["Image"]!.ToString(), cancellation) is not { } old) throw new RejectedException($"The image that {name} runs with is not on this server any more, so there would be no way back.");
        if (Digests(container, old) is not { Count: > 0 } known) throw new RejectedException($"The image of {name} was made on this server, so nobody offers a newer one.");
        var offered = await docker.OfferedAsync(image, cancellation);
        if (known.Contains(offered)) throw new RejectedException($"{name} already has the newest image of {image}.");
        var (size, files) = await OwnDataAsync(name, cancellation);

        return new ActionPlan($"Update the container {name} to the image that {image} means now ({Short(offered)}). It gets the same settings, networks and volumes, and is away for a moment. If the new one does not keep running or fails its health check, the old one comes back by itself. "
            + "Later, you can go back on the page \"Safety\". That brings back the old image, but not the old data: if this container keeps data, have a fresh backup first.", async token =>
        {
            await changes.MakeAsync(ChangeKind.UpdatedContainer, name, $"Container {name} has a newer image of {image}", ContainerUpdates.Remember(container, old, image, offered), token);
            var (before, now) = (Version(old), Version(await docker.ImageInfoAsync(image.ToString(), token)));
            return $"{name} runs with the newer image{(now.Length > 0 && now != before ? $", version {now}{(before.Length > 0 ? $" instead of {before}" : "")}" : "")}. The page \"Safety\" has the way back for {ServerChanges.KeepUpdatesFor.TotalDays:0} days.";
        }) { Estimate = size == 0 ? "" : $"Lost with the old container: {Text.Size(size)} that it wrote outside its volumes{(files.Count > 0 ? $", such as {string.Join(", ", files)}" : "")}." };
    }

    /// <summary>What another container of the same kind could not replace.</summary>
    private async Task RefuseSpecialAsync(string name, JsonNode container, CancellationToken cancellation)
    {
        var labels = container["Config"]?["Labels"] as JsonObject ?? [];
        if (labels.Any(l => l.Key.StartsWith("com.docker.swarm.", StringComparison.Ordinal) || l.Key.StartsWith("io.kubernetes.", StringComparison.Ordinal)))
            throw new RejectedException($"{name} belongs to a cluster, which makes and replaces its containers itself.");
        if (container["HostConfig"]?["AutoRemove"]?.GetValue<bool>() == true) throw new RejectedException($"{name} removes itself when it stops, so there would be no way back.");
        foreach (var other in await docker.ListAsync(cancellation))
            if (other?["HostConfig"]?["NetworkMode"]?.ToString() == $"container:{container["Id"]}") throw new RejectedException($"{other["Names"]?[0]?.ToString().TrimStart('/')} uses the network of {name}, and would lose it. Update both together by hand.");
    }

    /// <summary>What it wrote into itself, which goes away with it.</summary>
    private async Task<(long Size, IReadOnlyList<string> Files)> OwnDataAsync(string name, CancellationToken cancellation)
    {
        var size = await docker.OwnSizeAsync(name, cancellation);
        if (size == 0) return (0, []);
        var files = (await docker.ChangedFilesAsync(name, cancellation)).Where(f => !Fleeting().IsMatch(f)).ToList();
        if (files.Find(f => Database().IsMatch(f)) is { } data) throw new RejectedException($"{name} keeps data inside itself, in {Text.OneLine(data, 200)}, and an update would lose it. Give it a volume for that first.");
        if (size > MostOwnData) throw new RejectedException($"{name} has written {Text.Size(size)} outside its volumes, and an update would lose that. If it is data, give it a volume. If not, update it by hand.");
        // Folders come before what is in them, and the last ones say more.
        return (size, files.Where(f => !files.Exists(o => o.StartsWith(f + "/", StringComparison.Ordinal))).Take(3).Select(f => Text.OneLine(f, 100)).ToList());
    }

    /// <summary>The images from the publisher that this container counts as: the one it has, and the one that somebody went back from.</summary>
    internal static HashSet<string> Digests(JsonNode container, JsonNode image)
    {
        var all = (image["RepoDigests"] as JsonArray ?? []).Select(d => d!.ToString().Split('@')[^1]).ToHashSet(StringComparer.Ordinal);
        if (all.Count > 0 && ContainerUpdates.Read(container["Config"]?["Labels"], ContainerUpdates.RefusedLabel) is { } refused) all.Add(refused);
        return all;
    }

    /// <summary>What the publisher calls it, if anything.</summary>
    internal static string Version(JsonNode? image) => Text.OneLine(image?["Config"]?["Labels"]?["org.opencontainers.image.version"]?.ToString() ?? "", 60);

    internal static string Short(string digest) => digest.Split(':')[^1] is { Length: > 12 } hash ? hash[..12] : digest;

    [GeneratedRegex(@"^/(tmp|run|var/run|var/tmp|var/cache|var/log|dev|proc|sys)(/|$)|/\.cache(/|$)")]
    private static partial Regex Fleeting();

    [GeneratedRegex(@"\.(db|db3|sqlite|sqlite3|mdb|ibd|frm|rdb|aof|sql|dump)$|/PG_VERSION$", RegexOptions.IgnoreCase)]
    private static partial Regex Database();
}
