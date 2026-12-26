using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Guardkeep.Platform;
using Guardkeep.Watches;

namespace Guardkeep.History;

/// <summary>Which containers appeared, were replaced, started, stopped or were removed. All of them, watched or not.</summary>
/// <param name="isHere">Whether this server has Docker at all.</param>
public sealed class ContainerSource(DockerClient docker, TimeProvider clock, Func<bool>? isHere = null, Func<DateTimeOffset>? serverStarted = null) : IEventSource
{
    /// <param name="Image">Its id, which also differs when the same name stands for a newer build.</param>
    /// <param name="Environment">The names, each with a short hash of its value. The values themselves are often passwords.</param>
    internal sealed record Seen(string Id, string Image, string ImageName, bool IsRunning, DateTimeOffset StartedAt, long Restarts, SortedDictionary<string, string> Environment);

    public string Name => "containers";

    public async Task<Look> LookAsync(string? before, CancellationToken cancellation)
    {
        if (isHere?.Invoke() == false) return new Look(before ?? "{}", []);
        var last = before is null ? null : JsonSerializer.Deserialize<SortedDictionary<string, Seen>>(before);
        var now = new SortedDictionary<string, Seen>(StringComparer.Ordinal);
        var details = new Dictionary<string, JsonNode>();
        foreach (var name in await docker.NamesAsync(cancellation))
        {
            // One that removes itself was a job, and one of a restore test is Guardkeep's own.
            if (await docker.InspectAsync(name, cancellation) is not { } container || container["HostConfig"]?["AutoRemove"]?.GetValue<bool>() == true || container["Config"]?["Labels"]?[RestoreTests.Label] is not null) continue;
            (now[name], details[name]) = (Read(container), container);
        }

        return new Look(JsonSerializer.Serialize(now), last is null ? [] : [.. Timeline.Group(EventKind.Container, Compare(last, now, details, clock.GetUtcNow(), (serverStarted ?? (() => Boot.Started))()))]);
    }

    internal static IEnumerable<(DateTimeOffset At, string Name, string What)> Compare(IReadOnlyDictionary<string, Seen> last, IReadOnlyDictionary<string, Seen> now, IReadOnlyDictionary<string, JsonNode> details, DateTimeOffset at, DateTimeOffset serverStarted)
    {
        foreach (var (name, _) in last.Where(l => !now.ContainsKey(l.Key))) yield return (at, name, "was removed");
        foreach (var (name, seen) in now)
        {
            var created = TimeOf(details[name]["Created"], at);
            if (!last.TryGetValue(name, out var was))
                yield return (created, name, $"was created, from the image {seen.ImageName}");
            else if (was.Id != seen.Id)
                yield return (created, name, $"was created again{Differences(was, seen)}");
            else if (was.IsRunning && !seen.IsRunning)
                yield return (TimeOf(details[name]["State"]?["FinishedAt"], at), name, string.Create(CultureInfo.InvariantCulture, $"stopped with exit code {details[name]["State"]?["ExitCode"]}{(details[name]["State"]?["OOMKilled"]?.GetValue<bool>() == true ? ", because it needed too much memory" : "")}"));
            // After a start of the server, all of them start.
            else if (seen.IsRunning && was.StartedAt != seen.StartedAt && !(was.StartedAt < serverStarted && seen.StartedAt >= serverStarted))
                yield return (seen.StartedAt, name, seen.Restarts > was.Restarts ? "ended by itself, and Docker started it again" : was.IsRunning ? "was started again" : "was started");
        }
    }

    private static string Differences(Seen was, Seen seen)
    {
        var parts = new List<string>();
        if (was.ImageName != seen.ImageName) parts.Add($"from the image {seen.ImageName} instead of {was.ImageName}");
        else if (was.Image != seen.Image) parts.Add($"from another build of the image {seen.ImageName}");
        var names = was.Environment.Keys.Union(seen.Environment.Keys).Where(n => was.Environment.GetValueOrDefault(n) != seen.Environment.GetValueOrDefault(n)).Order(StringComparer.Ordinal).ToList();
        if (names.Count > 0) parts.Add($"with other values in its environment ({Text.OneLine(string.Join(", ", names), 200)})");
        return parts.Count == 0 ? "" : ", " + string.Join(", ", parts);
    }

    internal static Seen Read(JsonNode container)
    {
        var environment = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in (container["Config"]?["Env"] as JsonArray ?? []).Select(e => (e?.ToString() ?? "").Split('=', 2)))
            environment[pair[0]] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pair[^1])))[..8];
        var state = container["State"];
        return new Seen(container["Id"]?.ToString() ?? "", container["Image"]?.ToString() ?? "", container["Config"]?["Image"]?.ToString() ?? "", state?["Running"]?.GetValue<bool>() == true,
            TimeOf(state?["StartedAt"], DateTimeOffset.MinValue), container["RestartCount"]?.GetValue<long>() ?? 0, environment);
    }

    private static DateTimeOffset TimeOf(JsonNode? value, DateTimeOffset otherwise) =>
        DateTimeOffset.TryParse(value?.ToString(), CultureInfo.InvariantCulture, out var at) && at.Year > 1 ? at : otherwise;
}
