using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Guardkeep.Platform;

namespace Guardkeep.History;

/// <summary>When the server started the last time.</summary>
public static class Boot
{
    private const string IdFile = "/proc/sys/kernel/random/boot_id";

    public static DateTimeOffset Started => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>A name for this run of the system. Where the system has none, it is the time of the start.</summary>
    public static string Id() => File.Exists(IdFile) ? File.ReadAllText(IdFile).Trim() : Started.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>A clock is not exact, so without the id of the system a time must differ clearly.</summary>
    public static bool IsSame(string? last, string id) => last == id || (DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, out var before)
        && DateTimeOffset.TryParse(id, CultureInfo.InvariantCulture, out var now) && (now - before).Duration() < TimeSpan.FromMinutes(10));
}

public sealed class BootSource : IEventSource
{
    public string Name => "start";

    public Task<Look> LookAsync(string? before, CancellationToken cancellation)
    {
        var id = Boot.Id();
        return Task.FromResult(Boot.IsSame(before, id) ? new Look(before!, []) : new Look(id, [new ServerEvent(Boot.Started, EventKind.Start, "The server started")]));
    }
}

/// <summary>What dpkg wrote into its log, on Debian and Ubuntu. That also has what happened before Guardkeep came.</summary>
public sealed class PackageSource(string log, TimeProvider clock) : IEventSource
{
    public const string Log = "/var/log/dpkg.log";
    private const string Form = "yyyy-MM-dd HH:mm:ss";
    private static readonly TimeSpan Back = TimeSpan.FromDays(7);

    /// <summary>Lines of the same second may still follow.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

    public string Name => "packages";

    public async Task<Look> LookAsync(string? before, CancellationToken cancellation)
    {
        var now = clock.GetUtcNow();
        if (!DateTimeOffset.TryParse(before, CultureInfo.InvariantCulture, out var last)) last = now - Back;
        // The one before has what was written since the last look, when a new one was begun in between.
        var files = new[] { log + ".1", log }.Where(f => File.Exists(f) && File.GetLastWriteTimeUtc(f) >= last.UtcDateTime).ToList();
        if (files.Count == 0) return new Look(before ?? last.ToString("O", CultureInfo.InvariantCulture), []);

        var changes = new List<(DateTimeOffset At, string Text)>();
        var newest = last;
        foreach (var file in files)
            foreach (var line in await File.ReadAllLinesAsync(file, cancellation))
            {
                if (line.Length < Form.Length || !DateTime.TryParseExact(line.AsSpan(0, Form.Length), Form, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) continue;
                var at = new DateTimeOffset(local, clock.LocalTimeZone.GetUtcOffset(local)).ToUniversalTime();
                if (at <= last || at > now - Settled) continue;
                if (at > newest) newest = at;
                if (Read(line) is { } text) changes.Add((at, text));
            }

        return new Look(newest.ToString("O", CultureInfo.InvariantCulture), changes.Select(c => Timeline.ListOf(EventKind.Update, c.At, c.At, [c.Text])).ToList());
    }

    /// <summary><c>2026-12-26 10:00:01 upgrade nginx:amd64 1.24.0-1 1.24.0-2</c></summary>
    internal static string? Read(string line)
    {
        if (line.Split(' ') is not [_, _, var what, var package, var from, var to, ..]) return null;
        var name = package.Split(':')[0];
        return what switch
        {
            "upgrade" => $"{name} {from} → {to}",
            "install" => $"{name} {to} installed",
            "remove" or "purge" => $"{name} removed",
            _ => null,
        };
    }
}

/// <summary>What Windows wrote into its log about its updates.</summary>
public sealed class WindowsUpdateSource(IProcessRunner runner) : IEventSource
{
    private const string Query = "*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and (EventID=19)]]";

    /// <summary>What the virus scanner looks for. It comes several times a day.</summary>
    private const string Definitions = "KB2267602";

    public string Name => "updates";

    public async Task<Look> LookAsync(string? before, CancellationToken cancellation)
    {
        var result = await runner.RunAsync("wevtutil", ["qe", "System", $"/q:{Query}", "/c:50", "/rd:true", "/f:xml"], TimeSpan.FromSeconds(20), cancellation);
        if (result.ExitCode != 0) throw new ProcessFailedException($"wevtutil: {Text.OneLine(result.Combined, 200)}");
        var last = long.TryParse(before, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
        var all = Read(result.Output).ToList();
        return new Look(all.Select(u => u.Number).Append(last).Max().ToString(CultureInfo.InvariantCulture), all.Where(u => u.Number > last && !u.Title.Contains(Definitions, StringComparison.Ordinal))
            .Select(u => new ServerEvent(u.At, EventKind.Update, $"Update of Windows: {Text.OneLine(u.Title, 200)}") { Items = [u.Title] }).ToList());
    }

    internal static IEnumerable<(long Number, DateTimeOffset At, string Title)> Read(string output)
    {
        XElement all;
        try
        {
            all = XElement.Parse($"<all>{output}</all>");
        }
        catch (XmlException e)
        {
            throw new ProcessFailedException($"The log of the updates cannot be read: {e.Message}");
        }

        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        foreach (var entry in all.Elements(ns + "Event"))
        {
            var system = entry.Element(ns + "System");
            var title = entry.Element(ns + "EventData")?.Elements(ns + "Data").FirstOrDefault(d => (string?)d.Attribute("Name") == "updateTitle")?.Value;
            if (title is not null && long.TryParse(system?.Element(ns + "EventRecordID")?.Value, out var number)
                && DateTimeOffset.TryParse(system?.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value, CultureInfo.InvariantCulture, out var at)) yield return (number, at, title);
        }
    }
}

/// <summary>Which services of systemd started, stopped or failed. Only those that belong to the server: others come and go as they are needed.</summary>
public sealed class ServiceSource(IProcessRunner runner, Settings settings, TimeProvider clock, Func<string>? boot = null, Func<long>? uptime = null) : IEventSource
{
    /// <param name="Since">Microseconds after the start of the server.</param>
    private sealed record Unit(bool IsRunning, long Since);

    private sealed record State(string Boot, SortedDictionary<string, Unit> Units);

    private static readonly string[] Properties = ["Id", "Type", "UnitFileState", "ActiveState", "SubState", "Result", "ActiveEnterTimestampMonotonic", "InactiveEnterTimestampMonotonic"];
    private readonly Func<string> _boot = boot ?? Boot.Id;
    private readonly Func<long> _uptime = uptime ?? (() => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000));

    public string Name => "services";

    public async Task<Look> LookAsync(string? before, CancellationToken cancellation)
    {
        var result = await runner.RunAsync("systemctl", ["show", $"--property={string.Join(',', Properties)}", "*.service"], TimeSpan.FromSeconds(20), cancellation);
        if (result.ExitCode != 0) throw new ProcessFailedException($"systemctl: {Text.OneLine(result.Combined, 200)}");
        var last = before is null ? null : JsonSerializer.Deserialize<State>(before);
        // After a start of the server, everything is new. That is one event, and not of this source.
        if (last?.Boot is { } old && !Boot.IsSame(old, _boot())) last = null;

        var (now, uptime) = (clock.GetUtcNow(), _uptime());
        DateTimeOffset At(long since) => since <= 0 || since > uptime ? now : now - TimeSpan.FromMicroseconds(uptime - since);
        var units = new SortedDictionary<string, Unit>(StringComparer.Ordinal);
        var events = new List<(DateTimeOffset, string, string)>();
        foreach (var block in result.Output.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var values = block.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2).DistinctBy(p => p[0]).ToDictionary(p => p[0], p => p[1].Trim());
            string Of(string name) => values.GetValueOrDefault(name, "");
            var service = Of("Id").EndsWith(".service", StringComparison.Ordinal) ? Of("Id")[..^".service".Length] : "";
            if (service.Length == 0 || Of("Type") == "oneshot" || !(Of("UnitFileState") is "enabled" or "enabled-runtime" or "generated" || settings.Monitor.Services.Contains(service))) continue;

            var was = last?.Units.GetValueOrDefault(service);
            var isRunning = Of("ActiveState") is "active" or "reloading";
            if (!isRunning && Of("ActiveState") is "activating" or "deactivating" && Of("SubState") != "auto-restart")
            {
                // On its way. The next look sees where it went.
                if (was is not null) units[service] = was;
                continue;
            }

            _ = long.TryParse(Of(isRunning ? "ActiveEnterTimestampMonotonic" : "InactiveEnterTimestampMonotonic"), NumberStyles.None, CultureInfo.InvariantCulture, out var since);
            units[service] = new Unit(isRunning, since);
            if (last is null) continue;
            if (isRunning && was is null) events.Add((At(since), service, "was started, for the first time since Guardkeep knows this server"));
            else if (isRunning && was!.Since != since) events.Add((At(since), service, was.IsRunning ? "was started again" : "was started"));
            else if (!isRunning && was is { IsRunning: true }) events.Add((At(since), service, Of("Result") is "" or "success" ? "stopped" : $"failed ({Of("Result")})"));
        }

        // Its unit is gone from the memory of systemd.
        foreach (var (service, _) in (last?.Units ?? []).Where(u => u.Value.IsRunning && !units.ContainsKey(u.Key))) events.Add((now, service, "is gone"));
        return new Look(JsonSerializer.Serialize(new State(last?.Boot ?? _boot(), units)), [.. Timeline.Group(EventKind.Service, events)]);
    }
}
