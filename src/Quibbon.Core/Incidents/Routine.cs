using System.Globalization;
using System.Text;
using Quibbon.Security;

namespace Quibbon.Incidents;

/// <summary>
/// The automations that Quibbon knows by itself. Code collects the facts before any LLM is asked, and can write a plain report from
/// them. So a routine is of use without an LLM too, and when the LLM is away at night, the report still comes.
/// </summary>
public static class Routine
{
    public const string Security = "security", Cleanup = "cleanup";

    public const string CleanAction = "clean_disk", CleanTarget = "target";

    public const string LastReportTitle = "report of the last run of this task";

    private const int LongestReport = 3000;
    private const string LoginCheck = "failed_logins", SizeCheck = "directory_sizes";
    private const int MaxLogs = 3, MaxDirectories = 8, MaxNamed = 5;

    public static readonly IReadOnlyList<string> Kinds = [Security, Cleanup];

    /// <summary>What the LLM is told to do.</summary>
    public static string TaskOf(AutomationSettings automation) => automation.Task.Length > 0 ? automation.Task : automation.Kind switch
    {
        Security => "Review the security of this server for the last 24 hours. Look for signs of an attack in the logins and the web server logs, and for successful logins that look unusual. Leave out what is older. Suggest blocking an address only when it is clearly hostile and sent something in the last 3 hours, because an attack that is over needs no block. In the summary, say in a few short sentences what you looked at and what you found, with numbers.",
        Cleanup => "Check what uses the disk space, and suggest the cleanups that are worth it. In the summary, say in a few short sentences how full the disks are, what uses the most space, and what cleaning up would free.",
        _ => "",
    };

    /// <summary>What an earlier run of the same task reported, so that this one can say what is new. The LLM wrote it, and it may quote logs.</summary>
    /// <param name="earlier">The latest first.</param>
    /// <returns>Null when there is none, or when the task was another one then.</returns>
    public static string? LastReport(IEnumerable<Incident> earlier, AutomationSettings automation)
    {
        // The first one is the report. Later ones answer what a person asked about it.
        var last = earlier.Select(i => (Run: i, Report: i.Entries.FirstOrDefault(e => e.Kind == EntryKind.Diagnosis))).FirstOrDefault(r => r.Report is not null);
        if (last.Report is null || last.Run.Entries.FirstOrDefault(e => e.Kind == EntryKind.Task)?.Text != TaskOf(automation)) return null;
        return string.Create(CultureInfo.InvariantCulture, $"That run started at {last.Run.OpenedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC.\n{Text.Truncate(last.Report.Text, LongestReport)}");
    }

    /// <summary>The checks that always belong to it.</summary>
    public static IEnumerable<(string Check, Dictionary<string, string> Arguments)> Checks(string kind, Settings settings) => kind switch
    {
        Security => settings.Attacks.Logs.Take(MaxLogs).Select(l => ("top_clients", new Dictionary<string, string> { ["log"] = l })).Prepend((LoginCheck, [])).Concat(OperatingSystem.IsLinux() && settings.Monitor.Security.Enabled ? [(AccessProbe.CheckName, [])] : []),
        Cleanup => settings.Diagnostics.Directories.Take(MaxDirectories).Select(d => (SizeCheck, new Dictionary<string, string> { ["directory"] = d.Name })),
        _ => [],
    };

    /// <summary>What happened here since yesterday, as far as Quibbon noticed.</summary>
    public static string Recent(IEnumerable<Incident> incidents, DateTimeOffset now)
    {
        var problems = incidents.Where(i => i.RuleKey is not null).ToList();
        var recent = problems.Where(i => i.OpenedAt > now.AddDays(-1)).ToList();
        var open = problems.Where(i => i.State != IncidentState.Resolved).ToList();
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"Problems found in the last 24 hours: {recent.Count}. Still open: {open.Count}."));
        foreach (var incident in open.Take(MaxNamed)) text.Append(CultureInfo.InvariantCulture, $"\nOpen: {Text.OneLine(incident.Title, 120)}");
        if (open.Count > MaxNamed) text.Append(CultureInfo.InvariantCulture, $"\nAnd {open.Count - MaxNamed} more.");
        return text.ToString();
    }

    /// <summary>The report without an LLM: the numbers from the checks, without a judgement.</summary>
    public static string Report(Incident incident)
    {
        var lines = new List<string>();
        foreach (var entry in incident.Entries.Where(e => e.Kind == EntryKind.Check))
        {
            var text = entry.Text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
            if (text.Count == 0) continue;
            if (entry.Title.StartsWith(LoginCheck, StringComparison.Ordinal)) lines.AddRange(Logins(text));
            // Only what is new.
            else if (entry.Title.StartsWith(AccessProbe.CheckName, StringComparison.Ordinal)) lines.Add($"New ways into the server: {string.Join(' ', text.Skip(1).TakeWhile(l => !l.StartsWith("Accounts that", StringComparison.Ordinal)))}");
            // The size of the directory itself, and its largest part.
            else if (entry.Title.StartsWith(SizeCheck, StringComparison.Ordinal)) lines.Add(text.Count > 2 && !text[2].StartsWith("Largest", StringComparison.Ordinal) ? $"{text[0]}, most of it: {text[2]}" : text[0]);
            else if (entry.Title.StartsWith("overview", StringComparison.Ordinal)) lines.AddRange(text.Where(l => incident.Kind == Cleanup && l.StartsWith("Disk ", StringComparison.Ordinal)));
            else if (!entry.Title.StartsWith("top_clients", StringComparison.Ordinal)) lines.AddRange(text);
        }

        return string.Join('\n', lines.Select(l => Text.OneLine(l, 200)));
    }

    /// <summary>Of the failed ones only how many, and of the successful ones who it was.</summary>
    private static IEnumerable<string> Logins(List<string> text)
    {
        var successful = text.FindIndex(l => l.StartsWith("Successful ", StringComparison.Ordinal));
        var failed = successful < 0 ? text : text[..successful];
        yield return failed[0];
        if (successful < 0) yield break;
        foreach (var line in text.Skip(successful).Take(MaxNamed + 1)) yield return line;
        if (text.Count - successful - 1 is var named && named > MaxNamed) yield return string.Create(CultureInfo.InvariantCulture, $"And {named - MaxNamed} more.");
    }
}
