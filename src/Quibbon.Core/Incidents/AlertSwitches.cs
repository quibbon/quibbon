using Quibbon.Attacks;
using Quibbon.Platform;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Incidents;

/// <summary>A group of problems whose messages can be switched off together.</summary>
/// <param name="Keys">How the keys of its rules begin.</param>
public sealed record AlertTopic(string Id, string Title, params string[] Keys);

/// <summary>
/// Which problems send no messages. They are still found, investigated and shown on the dashboard. That somebody got in after an attack
/// is always told.
/// </summary>
public sealed class AlertSwitches
{
    private const string Watch = WatchResult.KeyPrefix;
    private const int MostProblems = 200;

    /// <param name="AttacksAtOnce">A message about each attack, not one summary a day.</param>
    private sealed record Kept(List<string> Topics, Dictionary<string, string> Problems, bool AttacksAtOnce = false);

    /// <summary>Not a topic of its own: it says how the attacks are told.</summary>
    public const string AtOnce = "attacks-at-once";
    public const string AtOnceTitle = "Each attack right away, not only in the summary at 8:00";

    public static IReadOnlyList<AlertTopic> Topics { get; } =
    [
        new("services", "Services, containers and failed jobs", "service:", $"{Watch}containers", $"{Watch}failed"),
        new("websites", "Websites, certificates and web servers", "website-", $"{Watch}certificate:", $"{Watch}configuration:", $"{Watch}web-errors:", $"{Watch}{IisWatch.Name}"),
        new("load", "CPU, memory and other limits", "cpu", "memory", $"{Watch}resources"),
        new("disks", "Disks", "disk:", "disk-soon:", "disk-missing:", $"{Watch}disk-health"),
        new("backups", "Backups and jobs that report in", $"{Watch}backup:", $"{Watch}{RestoreWatch.Name}:", $"{Watch}{JobWatch.Name}"),
        new("updates", "Updates and needed reboots", $"{Watch}updates", $"{Watch}reboot", IncidentDesk.NewerImage),
        new("applications", "Databases and other applications", $"{Watch}kit:", $"{Watch}value:", $"{Watch}{SqlServerWatch.Name}:"),
        new("security", "New accounts, SSH keys and open ports", $"{Watch}{SecurityWatch.Name}"),
        new("hardening", "The nightly hardening test", $"{Watch}{Hardening.Name}"),
        new("attacks", "Attacks", Attack.KeyPrefix),
    ];

    /// <summary>What a problem is about: the id of its topic, <c>questions</c> when a person or a task asked, or <c>other</c>.</summary>
    public static string TopicOf(string? key) => key is null ? "questions" : Topics.FirstOrDefault(t => IsAbout(t, key))?.Id ?? "other";

    private static bool IsAbout(AlertTopic topic, string key) => topic.Keys.Any(k => key.StartsWith(k, StringComparison.Ordinal));

    private readonly string? _path;
    private readonly Lock _lock = new();
    private Kept _kept;

    /// <param name="path">Null: nothing is kept.</param>
    public AlertSwitches(string? path)
    {
        _path = path;
        _kept = (path is null ? null : OwnFile.Read<Kept>(path)) is { Topics: not null, Problems: not null } kept ? kept : new Kept([], []);
    }

    public bool IsOn(AlertTopic topic)
    {
        lock (_lock) return !_kept.Topics.Contains(topic.Id);
    }

    /// <summary>The single problems without messages: their keys and titles.</summary>
    public IReadOnlyDictionary<string, string> Problems
    {
        get
        {
            lock (_lock) return _kept.Problems;
        }
    }

    /// <param name="key">The key of the rule. A question of a person has none, and is always answered.</param>
    public bool IsSilent(string? key)
    {
        if (key is null || !CanBeSilent(key)) return false;
        if (IsCollected(key)) return true;
        lock (_lock) return _kept.Problems.ContainsKey(key) || Topics.Any(t => _kept.Topics.Contains(t.Id) && IsAbout(t, key));
    }

    public bool AttacksAtOnce
    {
        get
        {
            lock (_lock) return _kept.AttacksAtOnce;
        }
    }

    /// <summary>An attack that needs nobody at once. It sends no message of its own, but is part of the daily summary.</summary>
    public bool IsCollected(string? key)
    {
        if (key?.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal) != true || !CanBeSilent(key) || Attack.IsAnsweredKey(key)) return false;
        lock (_lock) return !_kept.AttacksAtOnce && !_kept.Topics.Contains("attacks") && !_kept.Problems.ContainsKey(key);
    }

    public static bool CanBeSilent(string key) => !key.StartsWith($"{Attack.KeyPrefix}login:", StringComparison.Ordinal);

    /// <returns>False when there is no such topic.</returns>
    public bool SwitchTopic(string id, bool on)
    {
        if (id == AtOnce)
        {
            lock (_lock) Keep(_kept with { AttacksAtOnce = on });
            return true;
        }

        if (Topics.All(t => t.Id != id)) return false;
        lock (_lock) Keep(_kept with { Topics = [.. _kept.Topics.Where(t => t != id), .. on ? Array.Empty<string>() : [id]] });
        return true;
    }

    /// <returns>False when messages about it cannot be switched off.</returns>
    public bool SwitchProblem(string key, string title, bool on)
    {
        if (!on && !CanBeSilent(key)) return false;
        lock (_lock)
        {
            if (!on && _kept.Problems.Count >= MostProblems) return false;
            var problems = _kept.Problems.Where(p => p.Key != key).ToDictionary();
            if (!on) problems[key] = title;
            Keep(_kept with { Problems = problems });
        }

        return true;
    }

    private void Keep(Kept kept)
    {
        if (_path is not null) OwnFile.Write(_path, kept);
        _kept = kept;
    }
}
