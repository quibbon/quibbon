using System.Globalization;
using Guardkeep.Platform;

namespace Guardkeep.Incidents;

/// <summary>
/// Knows the automations and when each runs next. Those of the settings file can only be paused here. Others are made on the dashboard and
/// kept in Guardkeep's data. Times of day are the server's local time.
/// </summary>
public sealed class AutomationSchedule
{
    /// <summary>For automations that a dashboard makes. Every run may ask an LLM, which can cost money.</summary>
    private const int MostOwn = 50, ShortestInterval = 5, LongestName = 60, LongestTask = 4000;

    private sealed record Kept(List<AutomationSettings> Tasks, List<string> Paused);

    private readonly TimeProvider _clock;
    private readonly IReadOnlyList<AutomationSettings> _settings;
    private readonly string? _path;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _next = [];
    private List<AutomationSettings> _own;
    private HashSet<string> _paused;

    /// <param name="lastRun">When an automation last ran, from before a restart.</param>
    /// <param name="path">Where those of the dashboard are kept.</param>
    public AutomationSchedule(IReadOnlyList<AutomationSettings> automations, Func<string, DateTimeOffset?> lastRun, TimeProvider clock, string? path = null)
    {
        (_clock, _settings, _path) = (clock, automations, path);
        var kept = path is null ? null : OwnFile.Read<Kept>(path);
        // One that the settings file now has too is the one of the settings file.
        _own = (kept?.Tasks ?? []).Where(t => ProblemsOf(t).Count == 0 && automations.All(a => a.Name != t.Name)).ToList();
        foreach (var own in _own) own.MayAct = false;
        _paused = [.. kept?.Paused ?? []];
        var now = clock.GetUtcNow();
        foreach (var automation in All)
        {
            // An interval goes on where it was, so frequent restarts do not put it off forever. A missed time of day is not made up for.
            var next = automation.EveryMinutes > 0 && lastRun(automation.Name) is { } last ? last.AddMinutes(automation.EveryMinutes) : Next(automation, now);
            _next[automation.Name] = next < now ? now : next;
        }
    }

    public IReadOnlyList<AutomationSettings> All
    {
        get
        {
            lock (_lock) return [.. _settings, .. _own];
        }
    }

    public AutomationSettings? Find(string name) => All.FirstOrDefault(a => a.Name == name);

    /// <summary>It was made on the dashboard, so it can be changed there.</summary>
    public bool IsOwn(string name)
    {
        lock (_lock) return _own.Exists(a => a.Name == name);
    }

    /// <returns>Null while it is paused.</returns>
    public DateTimeOffset? NextRun(string name)
    {
        lock (_lock) return !_paused.Contains(name) && _next.TryGetValue(name, out var next) ? next : null;
    }

    /// <summary>The automations whose time has come. Each is returned once and gets its next time.</summary>
    public IReadOnlyList<AutomationSettings> TakeDue()
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            var due = _settings.Concat(_own).Where(a => !_paused.Contains(a.Name) && _next[a.Name] <= now).ToList();
            foreach (var automation in due) _next[automation.Name] = Next(automation, now);
            return due;
        }
    }

    /// <summary>Adds an automation, or replaces one.</summary>
    /// <param name="replaces">The name it had, or empty for a new one.</param>
    /// <exception cref="RejectedException">It is not complete, or not one that may be changed here.</exception>
    public void Save(AutomationSettings automation, string replaces)
    {
        automation = new AutomationSettings
        {
            Name = Text.Clean(automation.Name).Trim(), Kind = automation.Kind, Task = Text.Clean(automation.Task).Trim(), EveryMinutes = automation.EveryMinutes, At = automation.At, Days = [.. automation.Days.Distinct()], Report = automation.Reports,
            // Whether something may run without asking is only decided in the settings file, which needs an administrator.
            MayAct = false,
        };
        if (automation.Name.Length > LongestName || automation.Name.Contains('\n', StringComparison.Ordinal)) throw new RejectedException($"The name can have {LongestName} characters.");
        if (automation.Task.Length > LongestTask) throw new RejectedException($"The task can have {LongestTask} characters.");
        if (automation.EveryMinutes is > 0 and < ShortestInterval) throw new RejectedException($"The shortest interval is {ShortestInterval} minutes, because every run may use tokens.");
        if (ProblemsOf(automation) is [var problem, ..]) throw new RejectedException(problem);
        lock (_lock)
        {
            var place = replaces.Length > 0 ? _own.FindIndex(a => a.Name == replaces) : -1;
            if (replaces.Length > 0 && place < 0) throw new RejectedException("This automation cannot be changed here. It is in the settings file, or it was deleted.");
            if (automation.Name != replaces && _settings.Concat(_own).Any(a => string.Equals(a.Name, automation.Name, StringComparison.OrdinalIgnoreCase) && a.Name != replaces)) throw new RejectedException("There is already an automation with this name.");
            if (place < 0 && _own.Count >= MostOwn) throw new RejectedException($"There can be {MostOwn} automations of this kind.");

            var own = _own.ToList();
            if (place < 0) own.Add(automation);
            else own[place] = automation;
            var paused = _paused.Where(p => p != replaces || p == automation.Name).ToHashSet();
            if (replaces.Length > 0 && _paused.Contains(replaces)) paused.Add(automation.Name);
            Keep(own, paused);
            if (replaces.Length > 0) _next.Remove(replaces);
            _next[automation.Name] = Next(automation, _clock.GetUtcNow());
        }
    }

    /// <returns>False when there is none that may be deleted here.</returns>
    public bool Delete(string name)
    {
        lock (_lock)
        {
            if (!_own.Exists(a => a.Name == name)) return false;
            Keep(_own.Where(a => a.Name != name).ToList(), _paused.Where(p => p != name).ToHashSet());
            _next.Remove(name);
            return true;
        }
    }

    /// <summary>It does not start by itself until it is resumed. A person can still run it.</summary>
    public bool Pause(string name, bool pause)
    {
        lock (_lock)
        {
            if (_settings.Concat(_own).FirstOrDefault(a => a.Name == name) is not { } automation) return false;
            Keep(_own, pause ? [.. _paused, name] : _paused.Where(p => p != name).ToHashSet());
            if (!pause) _next[name] = Next(automation, _clock.GetUtcNow());
            return true;
        }
    }

    /// <summary>Written first, so what is not kept does not look as if it were.</summary>
    private void Keep(List<AutomationSettings> own, HashSet<string> paused)
    {
        if (_path is not null) OwnFile.Write(_path, new Kept(own, [.. paused]));
        (_own, _paused) = (own, paused);
    }

    private DateTimeOffset Next(AutomationSettings automation, DateTimeOffset now)
    {
        if (automation.EveryMinutes > 0) return now.AddMinutes(automation.EveryMinutes);

        var zone = _clock.LocalTimeZone;
        var time = ParseTime(automation.At)!.Value;
        var days = automation.Days.Select(d => ParseDay(d)!.Value).ToHashSet();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        for (var offset = 0; ; offset++)
        {
            var local = today.AddDays(offset).ToDateTime(time);
            if (days.Count > 0 && !days.Contains(local.DayOfWeek)) continue;
            // When the clocks go forward, an hour does not exist.
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            var at = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
            if (at > now) return at;
        }
    }

    /// <returns>What is wrong with it, for the person who wrote it.</returns>
    public static IReadOnlyList<string> ProblemsOf(AutomationSettings automation)
    {
        var problems = new List<string>();
        void Require(bool fine, string problem)
        {
            if (!fine) problems.Add(problem);
        }

        Require(automation.Name.Length > 0, "It needs a name.");
        Require(automation.Kind.Length == 0 || Routine.Kinds.Contains(automation.Kind), $"kind must be one of {string.Join(", ", Routine.Kinds)}, or left out.");
        Require(automation.Kind.Length > 0 || !string.IsNullOrWhiteSpace(automation.Task), "set kind or task.");
        Require(automation.EveryMinutes != 0 != automation.At.Length > 0, "set exactly one of everyMinutes and at.");
        Require(automation.EveryMinutes is >= 0 and <= 10080, "everyMinutes must be between 1 and 10080.");
        Require(automation.At.Length == 0 || ParseTime(automation.At) is not null, "at must be a time such as 03:00.");
        Require(automation.Days.Count == 0 || automation.At.Length > 0, "days needs at.");
        foreach (var day in automation.Days) Require(ParseDay(day) is not null, $"'{day}' is not a day such as Sunday.");
        return problems;
    }

    public static TimeOnly? ParseTime(string text) => TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    public static DayOfWeek? ParseDay(string text) => Enum.GetValues<DayOfWeek>().Cast<DayOfWeek?>().FirstOrDefault(d => string.Equals(d.ToString(), text, StringComparison.OrdinalIgnoreCase));

    public static string Describe(AutomationSettings automation) =>
        automation.EveryMinutes > 0 ? automation.EveryMinutes == 1 ? "every minute" : $"every {automation.EveryMinutes} minutes" : $"{(automation.Days.Count == 0 ? "every day" : string.Join(", ", automation.Days))} at {automation.At}";
}
