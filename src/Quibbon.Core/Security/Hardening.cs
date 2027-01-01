using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Watches;

namespace Quibbon.Security;

/// <summary>
/// The hardening test: whether this server is harder to break into than it has to be, once a night. <see cref="SecurityWatch"/> tells what is new;
/// this also tells what was wrong from the beginning. What it finds is a problem until it is repaired, or until a person says that it is intended.
/// </summary>
/// <param name="path">Keeps the last report, so that a restart does not start another test.</param>
public sealed class Hardening(IHardeningChecks checks, HardeningSettings settings, ServerChanges changes, TimeProvider clock, string path) : IWatch, IDisposable
{
    public const string Name = "hardening";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private HardeningReport? _last = OwnFile.Read<HardeningReport>(path) is { Items: not null, Checked: not null, NotChecked: not null } kept ? kept : null;

    public string Id => Name;

    /// <summary>It only looks whether it is time. The test itself runs once a day.</summary>
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    /// <summary>Somebody had it run, so there is something new to read.</summary>
    public event Action? Checked;

    public void Dispose() => _gate.Dispose();

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var report = await LastAsync(cancellation);
        var open = report.Items.Where(i => !i.IsAccepted).ToList();
        var (problems, tips) = (open.Where(i => i.Level > HardeningLevel.Tip).ToList(), open.Count(i => i.Level == HardeningLevel.Tip));
        var line = string.Create(CultureInfo.InvariantCulture, $"Hardening test: {(problems.Count == 0 ? "nothing important" : $"{problems.Count} to look at")}{(tips > 0 ? $", {tips} {(tips == 1 ? "tip" : "tips")}" : "")}{(report.NotChecked.Count > 0 ? $", {report.NotChecked.Count} of {report.NotChecked.Count + report.Checked.Count} parts could not be read" : "")}");
        return new WatchReading([.. problems.Select(i => new Finding(KeyOf(i), i.Title, i.Why) { ByRules = Explain(i) })], [line]) { Hardening = report };
    }

    /// <summary>Everything that was found the last time, after a new test if it is time for one.</summary>
    private async Task<HardeningReport> LastAsync(CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            if (_last is null || IsDue(_last.At)) await TestAsync(cancellation);
            return Current!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Tests now, because a person wants to know, or has repaired something.</summary>
    public async Task<HardeningReport> CheckAsync(CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            await TestAsync(cancellation);
        }
        finally
        {
            _gate.Release();
        }

        Checked?.Invoke();
        return Current!;
    }

    private async Task TestAsync(CancellationToken cancellation)
    {
        var report = await checks.RunAsync(_last, cancellation);
        OwnFile.Write(path, report);
        _last = report;
    }

    /// <summary>The last report, with what is accepted by now. Null: there was no test yet.</summary>
    public HardeningReport? Current => _last is not { } last ? null : last with { Items = [.. last.Items.Select(i => i with { IsAccepted = IsAccepted(i) })] };

    private bool IsAccepted(HardeningItem item) => changes.All.Any(c => c.Kind == ChangeKind.AcceptedFinding && c.Subject == item.Name && c.Data.GetValueOrDefault(AcceptFindingAction.State) == item.State);

    /// <summary>Also when the server was off at that time.</summary>
    private bool IsDue(DateTimeOffset last)
    {
        var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), clock.LocalTimeZone).DateTime;
        var at = now.Date + AutomationSchedule.ParseTime(settings.At)!.Value.ToTimeSpan();
        return TimeZoneInfo.ConvertTime(last, clock.LocalTimeZone).DateTime < (at > now ? at.AddDays(-1) : at);
    }

    /// <summary>With its state, so that something that got worse is a new problem with a new message, and not a line in an old one.</summary>
    private static string KeyOf(HardeningItem item) => $"{item.Name}@{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.State)))[..8]}";

    /// <param name="key">The name of a finding of this watch.</param>
    internal static string NameOf(string key) => key.LastIndexOf('@') is > 0 and var at ? key[..at] : key;

    private static Diagnosis Explain(HardeningItem item) => new($"{item.Title}. {item.Why}", "The nightly hardening test found this. It works with fixed rules, so no AI was needed. After a repair, choose \"Test now\" under \"Safety\", or wait for the next night.", item.Level == HardeningLevel.Urgent ? "high" : "medium") { Steps = item.Steps };

    /// <summary>For the AI, and for a person who asks it.</summary>
    internal static string Describe(HardeningReport report)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Looked at: {string.Join(", ", report.Checked)}.");
        foreach (var not in report.NotChecked) text.AppendLine(CultureInfo.InvariantCulture, $"Could not look at {not}");
        if (report.Items.Count == 0) text.AppendLine("Nothing was found.");
        foreach (var item in report.Items) text.AppendLine(CultureInfo.InvariantCulture, $"- {item.Level}{(item.IsAccepted ? ", accepted by a person as intended" : "")}: {item.Title}. {item.Why}");
        return text.ToString();
    }
}

/// <summary>Runs the hardening test again, for the dashboard and for the AI.</summary>
public sealed class HardeningProbe(Hardening hardening) : IProbe
{
    public const string CheckName = "hardening";

    public string Name => CheckName;
    public string Description => "Tests how well this server is protected against break-ins: the ways to sign in from outside, firewall, ports that should not be open, accounts, updates, and on Linux file permissions and the rights of containers, on Windows virus protection and file sharing.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) => Hardening.Describe(await hardening.CheckAsync(cancellation));
}

/// <summary>Remembers that something the hardening test found is meant to be so. Quibbon offers it by itself with every such problem, and "Undo" takes it back.</summary>
public sealed class AcceptFindingAction(Hardening hardening, ServerChanges changes) : IServerAction
{
    public const string ActionName = "accept_finding", Finding = "finding";

    /// <summary>What is remembered: how it was when it was accepted.</summary>
    internal const string State = "state";

    public string Name => ActionName;
    public string Description => "Confirms that something the hardening test found is intended, so that it is no problem any more. It changes nothing on the server. Only a person can know that.";
    public bool AlwaysAsks => true;
    public bool OnlyRemembers => true;
    public IReadOnlyList<Parameter> Parameters => [new(Finding, "The name of what was found, such as port-6379 or firewall")];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var item = hardening.Current?.Items.FirstOrDefault(i => i.Name == arguments[Finding] && !i.IsAccepted) ?? throw new RejectedException($"The hardening test did not find '{Text.OneLine(arguments[Finding], 80)}', or it is accepted already.");
        // With how it is now, so that something worse is not accepted unseen.
        return Task.FromResult(new ActionPlan($"Confirm that this is intended, and change nothing on the server:\n- {item.Title} ({Text.OneLine(item.State, 300)})", async token =>
        {
            await changes.MakeAsync(ChangeKind.AcceptedFinding, item.Name, $"Marked as intended: {item.Title}", new() { [State] = item.State }, token);
            return "Quibbon knows this now. You are asked again if it changes.";
        }));
    }
}
