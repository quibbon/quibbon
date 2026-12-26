using System.Globalization;
using System.Text.Json;
using Guardkeep.Actions;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>Tells when the publisher of an image offers a newer one under the name that a container uses. It only asks; nothing is downloaded.</summary>
/// <param name="path">The file that remembers since when each one waits.</param>
public sealed class ImageWatch(Settings settings, DockerClient docker, string path, TimeProvider clock) : IWatch
{
    public const string Name = "images";

    /// <summary>The publisher is asked twice a day at most. Some of them count.</summary>
    private static readonly TimeSpan AskEvery = TimeSpan.FromHours(12);
    private readonly Dictionary<string, (DateTimeOffset At, string Digest)> _offered = [];

    public string Id => Name;
    public TimeSpan Every => TimeSpan.FromHours(1);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var limits = settings.Monitor.Containers;
        var now = clock.GetUtcNow();
        var before = Load();
        var waiting = new Dictionary<string, DateTimeOffset>();
        var (findings, lines, newest) = (new List<Finding>(), new List<string>(), 0);
        foreach (var name in settings.Monitor.Services.Where(ServiceNames.IsContainer).Select(ServiceNames.Plain).Except(limits.IgnoreImages))
        {
            if (await docker.InspectAsync(name, cancellation) is not { } container || ImageName.Parse(container["Config"]?["Image"]?.ToString()) is not { } image) continue;
            if (await docker.ImageInfoAsync(container["Image"]!.ToString(), cancellation) is not { } info || UpdateContainerAction.Digests(container, info) is not { Count: > 0 } known) continue;
            string offered;
            try
            {
                offered = await OfferedAsync(image, now, cancellation);
            }
            catch (ProcessFailedException e)
            {
                // Such as one that needs a login. What was known stays known.
                if (before.TryGetValue(name, out var since)) waiting[name] = since;
                lines.Add($"Image of {name}: it is not known whether there is a newer one of {image}. {Text.OneLine(e.Message, 200)}");
                continue;
            }

            if (known.Contains(offered))
            {
                newest++;
                continue;
            }

            var first = waiting[name] = before.GetValueOrDefault(name, now);
            var days = (now - first).TotalDays;
            var made = DateTimeOffset.TryParse(info["Created"]?.ToString(), CultureInfo.InvariantCulture, out var at) && at.Year > 2000 ? $" from {at:yyyy-MM-dd}" : "";
            var version = UpdateContainerAction.Version(info);
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Image of {name}: there is a newer one of {image}, known for {days:0.#} days"));
            if (days >= limits.ImageDays)
                findings.Add(new Finding(name, $"There is a newer image for container {name}", $"{name} runs with an image of {image}{made}{(version.Length > 0 ? $", version {version}" : "")}. The publisher offers a newer one under the same name. Newer images often close security holes."));
        }

        if (waiting.Count != before.Count || waiting.Keys.Any(n => !before.ContainsKey(n))) AtomicFile.Write(path, JsonSerializer.Serialize(waiting));
        if (newest > 0) lines.Insert(0, $"Container images: {newest} {(newest == 1 ? "is" : "are")} the newest");
        return new WatchReading(findings, lines);
    }

    private async Task<string> OfferedAsync(ImageName image, DateTimeOffset now, CancellationToken cancellation)
    {
        if (_offered.TryGetValue(image.ToString(), out var last) && now - last.At < AskEvery) return last.Digest;
        var digest = await docker.OfferedAsync(image, cancellation);
        _offered[image.ToString()] = (now, digest);
        return digest;
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
