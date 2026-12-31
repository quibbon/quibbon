using System.Globalization;
using Quibbon.Attacks;
using Quibbon.History;
using Quibbon.Metrics;
using Quibbon.Platform;
using Quibbon.Watches;

namespace Quibbon.Rules;

/// <summary>A rule that holds. <paramref name="Key"/> identifies the problem, so the same one is reported only once.</summary>
public sealed record Problem(string Key, string Title, string Details)
{
    /// <summary>Whether an action whose mode is auto may run for it without a person.</summary>
    public bool MayActAlone { get; init; } = true;

    /// <inheritdoc cref="Attack.IsClear"/>
    public bool IsClearAttack { get; init; }

    /// <summary>Not null: an attack that the rules can explain without the LLM.</summary>
    public KnownAttack? Known { get; init; }

    /// <summary>Not null: a website is down. The same error has the same text.</summary>
    public string? Symptom { get; init; }

    /// <summary>With <see cref="Symptom"/>: the reason, if the rules can name it.</summary>
    public KnownOutage? Outage { get; init; }

    /// <inheritdoc cref="Finding.ByRules"/>
    public Incidents.Diagnosis? ByRules { get; init; }
}

public sealed record RuleChanges(IReadOnlyList<Problem> Opened, IReadOnlyList<string> ClosedKeys);

/// <summary>
/// Turns measurements into problems. A condition must hold for its configured time before it becomes a problem; a problem is
/// reported once and stays open until the condition is gone. Plain code: the LLM is only woken by what comes out of here.
/// </summary>
public sealed class RuleEngine(MonitorSettings settings, int maxAttacksPerHour = int.MaxValue, AutoBlock? autoBlock = null)
{
    /// <summary>A deployment removes a container and creates it again, which is not a problem.</summary>
    private static readonly TimeSpan ContainerHold = TimeSpan.FromSeconds(30);

    /// <summary>A disk may be mounted again, for example with other options.</summary>
    private static readonly TimeSpan DiskHold = TimeSpan.FromMinutes(1);

    /// <summary>What was just copied may be deleted soon.</summary>
    private static readonly TimeSpan ForecastHold = TimeSpan.FromHours(1);

    private readonly Dictionary<string, DateTimeOffset> _since = [];
    private readonly HashSet<string> _open = [];
    private Dictionary<string, Problem> _now = [];

    /// <summary>Since when a container with an open problem runs again.</summary>
    private readonly Dictionary<string, DateTimeOffset> _runsSince = [];
    private readonly Queue<DateTimeOffset> _attacks = [];

    /// <summary>Tells the engine which problems were already reported before a restart.</summary>
    public void Restore(IEnumerable<string> openKeys) => _open.UnionWith(openKeys);

    public bool IsOpen(string key) => _open.Contains(key);

    /// <summary>What the last round found for this rule, which can be another reason than when the problem opened. Null: nothing, or an attack.</summary>
    public Problem? Now(string key) => _now.GetValueOrDefault(key);

    public RuleChanges Evaluate(Snapshot snapshot)
    {
        while (_attacks.TryPeek(out var oldest) && snapshot.At - oldest >= TimeSpan.FromHours(1)) _attacks.Dequeue();
        var conditions = Conditions(snapshot).ToList();
        _now = conditions.DistinctBy(c => c.Problem.Key).ToDictionary(c => c.Problem.Key, c => c.Problem);
        var keys = _now.Keys.ToHashSet();
        // What cannot be read now may still be so, and its time goes on.
        bool IsUnknownWatch(string key) => key.StartsWith(WatchResult.KeyPrefix, StringComparison.Ordinal) && (snapshot.Watches is null || snapshot.Watches.Any(w => !w.IsKnown && w.Owns(key)));
        foreach (var gone in _since.Keys.Where(k => !keys.Contains(k) && !IsUnknownWatch(k)).ToList()) _since.Remove(gone);

        var opened = new List<Problem>();
        foreach (var (problem, hold) in conditions)
        {
            _since.TryAdd(problem.Key, snapshot.At);
            if (snapshot.At - _since[problem.Key] >= hold && _open.Add(problem.Key)) opened.Add(problem);
        }

        // Then the attack may be the reason, which the rules cannot say.
        var isStrained = _open.Any(k => keys.Contains(k) && (k is "cpu" or "memory" || k.StartsWith("website-", StringComparison.Ordinal)));
        foreach (var attack in snapshot.Attacks ?? [])
        {
            keys.Add(attack.Key);
            // A public server is attacked all day long. Somebody who got in, or got a file, is always worth a message.
            if (_open.Contains(attack.Key) || (_attacks.Count >= maxAttacksPerHour && !attack.GotIn && !attack.IsAnswered && !(attack.IsClear && autoBlock?.IsOn == true))) continue;
            _open.Add(attack.Key);
            _attacks.Enqueue(snapshot.At);
            opened.Add(new Problem(attack.Key, attack.Title, attack.Details) { MayActAlone = attack.MayActAlone, IsClearAttack = attack.IsClear, Known = isStrained ? null : attack.Known });
        }

        // A state that could not be read says nothing: it neither opens a problem nor closes one.
        var unknown = snapshot.Services.Where(s => s.State is ServiceState.Unknown or ServiceState.Changing).Select(s => ServiceKey(s.Name)).ToHashSet();
        // Docker starts a container that crashes again and again, so for a moment it runs. That is no end of the problem.
        foreach (var service in snapshot.Services.Where(s => ServiceNames.IsContainer(s.Name)))
        {
            var key = ServiceKey(service.Name);
            if (service.State != ServiceState.Running || !_open.Contains(key)) _runsSince.Remove(key);
            else if (_runsSince.TryAdd(key, snapshot.At) || snapshot.At - _runsSince[key] < ContainerHold) unknown.Add(key);
        }

        var closed = _open.Where(k => !keys.Contains(k) && !unknown.Contains(k) && !IsUnknownWatch(k) && !(snapshot.Attacks is null && k.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal))).ToList();
        _open.ExceptWith(closed);
        return new RuleChanges(opened, closed);
    }

    private static string ServiceKey(string name) => $"service:{name}";

    private IEnumerable<(Problem Problem, TimeSpan Hold)> Conditions(Snapshot snapshot)
    {
        foreach (var service in snapshot.Services.Where(s => s.State is ServiceState.Stopped or ServiceState.NotFound or ServiceState.Unhealthy))
        {
            var container = ServiceNames.IsContainer(service.Name);
            var state = service.State switch
            {
                ServiceState.Stopped => "stopped",
                ServiceState.Unhealthy => "unhealthy",
                _ => container ? "missing" : "not installed",
            };
            yield return (new Problem(ServiceKey(service.Name), $"{(container ? "Container" : "Service")} {ServiceNames.Plain(service.Name)} is {state}",
                $"{(container ? "Docker" : "The service manager")} reports the {ServiceNames.Describe(service.Name)} as {service.State}.") { MayActAlone = !settings.IsAddedService(service.Name) }, container ? ContainerHold : TimeSpan.Zero);
        }

        foreach (var site in snapshot.Websites)
        {
            if (settings.Websites.Find(w => w.Name == site.Name) is not { } rule) continue;
            if (!site.Up && snapshot.Services.Any(s => s.Name == rule.Service && s.State == ServiceState.StoppedOnPurpose)) continue;
            // Whoever gets into the dashboard could add a website that is always down, to have something happen.
            var mayActAlone = !settings.IsAddedWebsite(site.Name);
            if (!site.Up)
                yield return (new Problem($"website-down:{site.Name}", $"Website {site.Name} is down",
                    $"{(site.StatusCode is null ? $"{site.Url} does not answer: {site.Error}." : site.Error is { } wrong ? $"{site.Url} answers, but not as it should. {wrong}" : $"{site.Url} answers with status {site.StatusCode}.")}")
                {
                    MayActAlone = mayActAlone, Symptom = $"{site.StatusCode} {site.Error}".Trim(),
                    Outage = KnownOutage.Of(site, snapshot.Services.Any(s => s.Name == rule.Service && s.State is ServiceState.Stopped or ServiceState.NotFound) ? rule.Service : null),
                }, TimeSpan.FromMinutes(rule.DownMinutes));
            else if (rule.SlowMs > 0 && site.LatencyMs > rule.SlowMs)
                yield return (new Problem($"website-slow:{site.Name}", $"Website {site.Name} is slow",
                    $"{site.Url} took {site.LatencyMs} ms to answer; the limit is {rule.SlowMs} ms.") { MayActAlone = mayActAlone }, TimeSpan.FromMinutes(rule.SlowMinutes));
        }

        var machine = snapshot.Machine;
        if (Exceeds(settings.Cpu, machine.CpuPercent))
            yield return (new Problem("cpu", "CPU usage is high", Limit("CPU usage", machine.CpuPercent, settings.Cpu)), TimeSpan.FromMinutes(settings.Cpu.Minutes));
        if (Exceeds(settings.Memory, machine.MemoryPercent))
            yield return (new Problem("memory", "Memory usage is high", Limit("Memory usage", machine.MemoryPercent, settings.Memory)), TimeSpan.FromMinutes(settings.Memory.Minutes));
        foreach (var disk in machine.Disks)
        {
            var own = settings.Disks.Find(d => d.Is(disk.Name));
            if (!(own?.Enabled ?? settings.Disk.Enabled)) continue;
            var minutes = own?.Minutes ?? settings.Disk.Minutes;
            var limit = new ThresholdSettings { Percent = own?.Percent ?? (own?.FreeGb is null ? settings.Disk.Percent : 100), Minutes = minutes };
            var details = Exceeds(limit, disk.UsedPercent) ? Limit($"Disk {disk.Name}", disk.UsedPercent, limit)
                : own?.FreeGb is { } least && disk.FreeBytes < least * (1L << 30) ? string.Create(CultureInfo.InvariantCulture, $"Disk {disk.Name} has {Text.Size(disk.FreeBytes)} free; the limit is {least:0.#} GB{For(minutes)}.") : null;
            if (details is not null) yield return (new Problem($"disk:{disk.Name}", $"Disk {disk.Name} is almost full", details) { MayActAlone = !settings.IsChosenDisk(disk.Name) }, TimeSpan.FromMinutes(minutes));
            else if (snapshot.Forecasts.FirstOrDefault(f => f.Name == disk.Name) is { } forecast && settings.History.DiskFullDays is > 0 and var most)
            {
                var key = $"disk-soon:{disk.Name}";
                // A forecast goes up and down a little. That must not open and close the problem all the time.
                if (forecast.Days <= (_open.Contains(key) ? most * 1.5 : most))
                    yield return (new Problem(key, $"Disk {disk.Name} will be full in about {DiskForecast.Span(forecast.Days)}", $"Disk {disk.Name} is {disk.UsedPercent:0}% full with {Text.Size(disk.FreeBytes)} free, and will be {forecast.Describe()}.") { MayActAlone = !settings.IsChosenDisk(disk.Name) }, ForecastHold);
            }
        }

        foreach (var watch in snapshot.Watches ?? [])
            foreach (var finding in watch.Findings)
                yield return (new Problem(watch.KeyOf(finding), finding.Title, finding.Details) { MayActAlone = !settings.IsAddedWatch(watch.Id), ByRules = finding.ByRules }, TimeSpan.FromMinutes(finding.Minutes));

        foreach (var missing in settings.Disks.Where(d => d.Required && !machine.Disks.Any(m => d.Is(m.Name))))
            yield return (new Problem($"disk-missing:{missing.Path}", $"Disk {missing.Path} is not there", $"No disk is mounted at {missing.Path}, or Quibbon cannot see it. Whatever writes there may now fill another disk."), DiskHold);
    }

    private static bool Exceeds(ThresholdSettings threshold, double value) => threshold.Enabled && value > threshold.Percent;

    private static string Limit(string what, double value, ThresholdSettings threshold) =>
        string.Create(CultureInfo.InvariantCulture, $"{what} is at {value:0.#}%; the limit is {threshold.Percent:0.#}%{For(threshold.Minutes)}.");

    private static string For(double minutes) => minutes > 0 ? string.Create(CultureInfo.InvariantCulture, $" for {minutes:0.#} min") : "";
}
