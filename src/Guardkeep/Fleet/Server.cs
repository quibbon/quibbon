using System.Text.Json;
using Guardkeep.Actions;
using Guardkeep.Attacks;
using Guardkeep.Incidents;
using Guardkeep.Probes;
using Guardkeep.Security;

namespace Guardkeep.Fleet;

public enum ServerOperation
{
    Summary,
    State,
    Incident,
    Check,
    Ask,
    Say,
    Approve,
    Decline,
    RunAutomation,
    Unblock,
    Undo,
    SaveAutomation,
    DeleteAutomation,
    PauseAutomation,
    SwitchAlerts,
    Plan,
    Execute,

    /// <summary>For a server that uses the LLM of the hub: what it wants to know from it.</summary>
    NextQuestion,
    Answer,
}

/// <summary>What a dashboard, or the AI of a hub, can ask of a server. There is nothing else to ask for.</summary>
/// <param name="Name">The incident, check, action, automation, address or change.</param>
public sealed record ServerRequest(ServerOperation Operation, string Name = "")
{
    public string Proposal { get; init; } = "";
    public string Text { get; init; } = "";
    public Dictionary<string, string> Arguments { get; init; } = [];
    public List<string> Evidence { get; init; } = [];
    public string By { get; init; } = "";

    /// <summary>With <see cref="ServerOperation.Answer"/>: there is no answer, and the text says why.</summary>
    public bool Failed { get; init; }
}

/// <param name="Status">An HTTP status code, because most answers go straight to a browser.</param>
/// <param name="Json">The answer, or empty.</param>
/// <param name="Message">Why it did not work.</param>
public sealed record ServerResponse(int Status, string Json = "", string Message = "")
{
    /// <summary>Nothing was sent, so nothing happened.</summary>
    public const int NotConnected = 503;

    /// <summary>The request was sent, and nobody knows what became of it.</summary>
    public const int Lost = 502;

    public bool IsOk => Status is 200 or 204;

    public static readonly ServerResponse Done = new(204);
    public static readonly ServerResponse BadRequest = new(400);
    public static readonly ServerResponse NotFound = new(404);
    public static readonly ServerResponse Conflict = new(409);

    public static ServerResponse Of<T>(T value) => new(200, JsonSerializer.Serialize(value, IncidentStore.Json));

    public T Read<T>() => JsonSerializer.Deserialize<T>(Json, IncidentStore.Json) ?? throw new JsonException("The answer is empty.");
}

public interface IServer
{
    /// <param name="cancellation">Stops an action halfway on this server; on another one only the waiting ends.</param>
    Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation);
}

/// <param name="Diagnosis">What the server's own AI found, if it did.</param>
public sealed record OpenIncident(string Id, string Title, IncidentState State, string Diagnosis = "")
{
    /// <summary>Messages about it are switched off, also those of a hub.</summary>
    public bool IsSilent { get; init; }

    public bool CanBeSilent { get; init; }

    public DateTimeOffset? OpenedAt { get; init; }
}

/// <summary>A check or an action, as a hub's AI sees it.</summary>
public sealed record Offer(string Name, string Description, IReadOnlyList<Parameter> Parameters);

/// <summary>A server in short, which a hub reads every few seconds.</summary>
/// <param name="Overview">The latest measurements in words, for the AI.</param>
/// <param name="AlertsItself">It has alerts of its own, so the hub stays quiet about its incidents.</param>
public sealed record ServerSummary(string Machine, string System, bool DryRun, double Cpu, double Memory, double FullestDisk, string Overview, bool AlertsItself, bool HubMayManage,
    IReadOnlyList<OpenIncident> Open, IReadOnlyList<Offer> Checks, IReadOnlyList<Offer> Actions)
{
    /// <summary>Of Guardkeep. An open port makes it matter that every server is up to date.</summary>
    public string Version { get; init; } = "";

    /// <summary>The name of the operating system, with its version.</summary>
    public string Os { get; init; } = "";

    public DateTimeOffset? UpSince { get; init; }

    /// <summary>On the fullest disk.</summary>
    public long DiskFree { get; init; }

    /// <summary>Bytes per second. Null: the server has an older Guardkeep, which does not tell.</summary>
    public double? NetworkIn { get; init; }

    public double? NetworkOut { get; init; }

    /// <summary>The CPU usage of the last hour, or as long as Guardkeep runs, in a few steps.</summary>
    public IReadOnlyList<double> Trend { get; init; } = [];

    /// <summary>It has questions for the LLM of the hub.</summary>
    public bool UsesHubLlm { get; init; }

    /// <summary>For the hub, which visits them from outside.</summary>
    public IReadOnlyList<Site> Websites { get; init; } = [];

    /// <summary>What the last automations found, for a server that has no Telegram of its own.</summary>
    public IReadOnlyList<AutomationReport> Reports { get; init; } = [];

    /// <summary>Why its Guardkeep needs an update, or empty.</summary>
    public string UpdateNotice { get; init; } = "";
}

/// <param name="At">When it was ready.</param>
/// <param name="IsFine">Nothing needs attention.</param>
public sealed record AutomationReport(string Name, DateTimeOffset At, string Text, bool IsFine);

/// <summary>The operations on incidents, which are the same for one server and for the hub's own investigations.</summary>
internal static class DeskOperations
{
    private const int MaxMessage = 4000;

    public static async Task<ServerResponse> CallAsync(IncidentDesk desk, IncidentStore store, ServerRequest request, string overview, CancellationToken cancellation)
    {
        var usable = !string.IsNullOrWhiteSpace(request.Text) && request.Text.Length <= MaxMessage;
        return request.Operation switch
        {
            ServerOperation.Incident => store.Find(request.Name) is { } incident ? ServerResponse.Of(incident) : ServerResponse.NotFound,
            ServerOperation.Ask => usable ? ServerResponse.Of(desk.Ask(request.Text, overview)) : ServerResponse.BadRequest,
            ServerOperation.Say => !usable ? ServerResponse.BadRequest : desk.Say(request.Name, request.Text) ? ServerResponse.Done : ServerResponse.Conflict,
            ServerOperation.Approve => await desk.ApproveAsync(request.Name, request.Proposal, request.By, cancellation) is { } result ? ServerResponse.Of(result) : ServerResponse.Conflict,
            ServerOperation.Decline => desk.Decline(request.Name, request.Proposal, request.By) ? ServerResponse.Done : ServerResponse.Conflict,
            _ => ServerResponse.BadRequest,
        };
    }

    /// <summary>For the list on the dashboard.</summary>
    public static object List(IncidentStore store, AlertSwitches? switches = null) =>
        // Automation runs that found nothing are reached through their automation.
        store.All.Where(i => !i.IsQuiet).Take(50).Select(i => new { i.Id, i.Title, i.State, i.OpenedAt, i.ResolvedAt, Severity = i.Diagnosis?.Severity, IsAttack = i.RuleKey?.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal) == true, IsSilent = switches?.IsSilent(i.RuleKey) == true, CanBeSilent = switches is not null && i.RuleKey is { } key && AlertSwitches.CanBeSilent(key) });
}

/// <summary>The server this Guardkeep looks after.</summary>
public sealed class LocalServer(Settings settings, LatestSnapshot latest, IncidentStore store, IncidentDesk desk, ProbeCatalog probes, IHarness harness, IBlocks blocks, AutomationSchedule schedule, HubModel? hubModel = null, IChanges? changes = null, AlertSwitches? switches = null, IEnumerable<IAnnouncer>? announcers = null, IFirewall? firewall = null) : IServer
{
    private const int TrendSteps = 40;
    private readonly DateTimeOffset _upSince = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
    private const string On = "on", Off = "off";
    private readonly AlertSwitches _switches = switches ?? new AlertSwitches(null);

    public static string Version => typeof(Settings).Assembly.GetName().Version!.ToString(3);

    /// <returns>Why no address can be blocked here and what to do about it, or null.</returns>
    public static string? WhyNotBlocking(Settings settings, IFirewall? firewall)
    {
        if (settings.Harness.Firewall.Enabled) return firewall?.Problem;
        var how = OperatingSystem.IsWindows() ? "set harness.firewall.enabled to true in guardkeep.json and restart Guardkeep" : "run sudo guardkeep edit and set harness.firewall.enabled to true";
        return $"Blocking is switched off on this server, so attackers are reported but cannot be blocked. To switch it on, {(firewall?.Problem is null ? "" : "first install iptables (on Debian and Ubuntu: sudo apt install iptables), then ")}{how}.";
    }

    // Less than a hub waits for an answer.
    private static readonly TimeSpan QuestionPatience = TimeSpan.FromSeconds(25);

    public static string DescribeLlm(Settings settings) => settings.LlmProvider is var provider && provider is "none" or "hub" ? provider : $"{provider}{(settings.Llm.Model.Length > 0 ? $" · {settings.Llm.Model}" : "")}";

    public async Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation)
    {
        try
        {
            switch (request.Operation)
            {
                case ServerOperation.Summary:
                    return ServerResponse.Of(Summary());
                case ServerOperation.State:
                    return ServerResponse.Of(await StateAsync(cancellation));
                case ServerOperation.Check:
                    return ServerResponse.Of(await probes.RunAsync(request.Name, request.Arguments, cancellation));
                case ServerOperation.Plan:
                    return ServerResponse.Of(await harness.PlanAsync(request.Name, request.Arguments, new ActionContext(request.Evidence), cancellation));
                case ServerOperation.Execute:
                    return ServerResponse.Of(await harness.ExecuteAsync(request.Name, request.Arguments, request.Text, new ActionContext(request.Evidence), request.By, cancellation));
                case ServerOperation.RunAutomation:
                    return schedule.Find(request.Name) is not { } automation ? ServerResponse.NotFound
                        : desk.Run(automation, latest.Overview, latest.UpdateNotice) is { } run ? ServerResponse.Of(run) : ServerResponse.Conflict;
                case ServerOperation.SaveAutomation:
                    schedule.Save(ReadAutomation(request.Text), request.Name);
                    return ServerResponse.Done;
                case ServerOperation.DeleteAutomation:
                    return schedule.Delete(request.Name) ? ServerResponse.Done : ServerResponse.NotFound;
                case ServerOperation.PauseAutomation:
                    return request.Text is not (On or Off) ? ServerResponse.BadRequest : schedule.Pause(request.Name, pause: request.Text == On) ? ServerResponse.Done : ServerResponse.NotFound;
                case ServerOperation.SwitchAlerts:
                    return request.Text is not (On or Off) ? ServerResponse.BadRequest : SwitchAlerts(request.Name, request.Text == On, request.By);
                case ServerOperation.Unblock:
                    return await blocks.UnblockAsync(request.Name, cancellation) ? ServerResponse.Done : ServerResponse.NotFound;
                case ServerOperation.Undo:
                    return changes is not null && await changes.UndoAsync(request.Name, cancellation) ? ServerResponse.Done : ServerResponse.NotFound;
                case ServerOperation.NextQuestion or ServerOperation.Answer when hubModel is null:
                    return ServerResponse.BadRequest with { Message = "This server does not use the LLM of the hub." };
                case ServerOperation.NextQuestion:
                    return await hubModel.NextAsync(request.Text, QuestionPatience, cancellation) is { } question ? ServerResponse.Of(question) : ServerResponse.Done;
                case ServerOperation.Answer:
                    return hubModel.Give(request.Name, request.Text, request.Failed) ? ServerResponse.Done : ServerResponse.NotFound;
                default:
                    return await DeskOperations.CallAsync(desk, store, request, "", cancellation);
            }
        }
        catch (RejectedException e)
        {
            return ServerResponse.BadRequest with { Message = e.Message };
        }
        catch (Exception e) when (e is ActionFailedException or Platform.ProcessFailedException or IOException)
        {
            return new ServerResponse(500, Message: e.Message);
        }
    }

    private static AutomationSettings ReadAutomation(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AutomationSettings>(json, IncidentStore.Json) is { Name: not null, Kind: not null, Task: not null, At: not null, Days: { } days } automation && !days.Contains(null!) ? automation : throw new RejectedException("The automation is not complete.");
        }
        catch (JsonException)
        {
            throw new RejectedException("The automation cannot be read.");
        }
    }

    /// <param name="name">A topic, a problem that is silent now, or the id of an incident, which stands for its problem.</param>
    private ServerResponse SwitchAlerts(string name, bool on, string by)
    {
        var (what, done) = AlertSwitches.Topics.FirstOrDefault(t => t.Id == name) is { } topic ? (topic.Title, _switches.SwitchTopic(name, on))
            : on && _switches.Problems.TryGetValue(name, out var title) ? (title, _switches.SwitchProblem(name, title, on))
            : store.Find(name) is { RuleKey: { } key } incident ? (incident.Title, _switches.SwitchProblem(key, incident.Title, on)) : ("", false);
        if (!done) return ServerResponse.NotFound;
        // Somebody who wants to stay unnoticed could switch them off first.
        foreach (var announcer in announcers ?? []) announcer.Announce($"{(on ? "🟢" : "🟠")} Messages about this are switched {(on ? "on" : "off")}, by {by}: {what}", quiet: on);
        return ServerResponse.Done;
    }

    /// <summary>Any command at all is approved on this server only, unless its settings say otherwise.</summary>
    private bool IsClosedToHub(string action) => action == AnyCommandAction.ActionName && !settings.Harness.AnyCommand.AllowFromHub;

    /// <returns>Why the hub may not ask for this, or null.</returns>
    public string? RefusalForHub(ServerRequest request) => request.Operation switch
    {
        ServerOperation.Plan or ServerOperation.Execute => IsClosedToHub(request.Name),
        ServerOperation.Approve => store.Find(request.Name)?.Proposals.FirstOrDefault(p => p.Id == request.Proposal) is { } proposal && IsClosedToHub(proposal.Action),
        _ => false,
    } ? "A command that is not one of the listed actions can only be approved on the server's own dashboard or in its own Telegram chat (harness.anyCommand.allowFromHub)." : null;

    public ServerSummary Summary()
    {
        var machine = latest.Current?.Machine;
        return new ServerSummary(Environment.MachineName, OperatingSystem.IsWindows() ? "Windows" : "Linux", harness.DryRun,
            machine?.CpuPercent ?? 0, machine?.MemoryPercent ?? 0, machine?.Disks.Select(d => d.UsedPercent).DefaultIfEmpty().Max() ?? 0, latest.Overview, settings.AlertsItself, settings.Fleet.Access == "manage",
            store.All.Where(i => i.State is not (IncidentState.Resolved or IncidentState.Answered)).Take(50).Select(i => new OpenIncident(i.Id, i.Title, i.State, i.Diagnosis is { } d ? $"{d.Summary} Cause: {d.Cause}" : "") { IsSilent = _switches.IsSilent(i.RuleKey), CanBeSilent = i.RuleKey is { } key && AlertSwitches.CanBeSilent(key), OpenedAt = i.OpenedAt }).ToList(),
            probes.All.Select(p => new Offer(p.Name, p.Description, p.Parameters)).ToList(),
            harness.Available.Where(a => !IsClosedToHub(a.Name)).Select(a => new Offer(a.Name, a.Description, a.Parameters)).ToList())
        {
            Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, UpSince = _upSince,
            DiskFree = machine?.Disks.MaxBy(d => d.UsedPercent)?.FreeBytes ?? 0, NetworkIn = machine?.NetworkInBytesPerSecond, NetworkOut = machine?.NetworkOutBytesPerSecond,
            Trend = latest.CpuTrend(TrendSteps),
            Version = Version, UsesHubLlm = hubModel is not null, UpdateNotice = latest.UpdateNotice,
            // One with proposals is among the open incidents.
            Reports = [.. latest.Restart is { } restart ? [restart] : Array.Empty<AutomationReport>(), .. store.All.Where(i => i is { Automation: not null, State: IncidentState.Answered, Proposals.IsEmpty: true, Diagnosis: not null } && (i.Reports || !i.IsQuiet)).Take(5)
                .Select(i => new AutomationReport(i.Title, i.Entries.First(e => e.Kind == EntryKind.Diagnosis).At, i.Diagnosis!.Summary, i.IsQuiet))],
            Websites = settings.Monitor.Websites.Select(w => new Site(w.Name, w.Url, w.DownMinutes, latest.Current?.Websites.FirstOrDefault(s => s.Name == w.Name)?.Up)).ToList(),
        };
    }

    private async Task<object> StateAsync(CancellationToken cancellation)
    {
        IReadOnlyList<Block> active = [];
        IReadOnlyList<ServerChange> undoable = [];
        string? problem = null;
        try
        {
            active = await blocks.ListAsync(cancellation);
            if (changes is not null) undoable = await changes.ListAsync(cancellation);
        }
        catch (Helper.HelperException e)
        {
            problem = e.Message;
        }

        return new
        {
            Server = Environment.MachineName,
            harness.DryRun,
            Llm = hubModel?.Description ?? DescribeLlm(settings),
            Now = latest.Current,
            History = latest.History.Select(s => new { s.At, Cpu = s.Machine.CpuPercent, Memory = s.Machine.MemoryPercent, NetworkIn = s.Machine.NetworkInBytesPerSecond, NetworkOut = s.Machine.NetworkOutBytesPerSecond }),
            Automations = schedule.All.Select(a => new
            {
                a.Name,
                Schedule = AutomationSchedule.Describe(a),
                Next = schedule.NextRun(a.Name),
                IsPaused = schedule.NextRun(a.Name) is null, IsOwn = schedule.IsOwn(a.Name),
                a.Kind, a.Task, a.EveryMinutes, a.At, a.Days, a.Reports,
                Last = store.All.Where(i => i.Automation == a.Name).Select(i => new { i.Id, i.OpenedAt, i.State, i.IsQuiet }).FirstOrDefault(),
            }),
            TimeZone = TimeZoneInfo.Local.Id,
            Alerts = new
            {
                Topics = AlertSwitches.Topics.Select(t => new { t.Id, t.Title, IsOn = _switches.IsOn(t) }),
                Problems = _switches.Problems.Select(p => new { Id = p.Key, Title = p.Value }),
                // Without a channel, there are no messages at all.
                settings.AlertsItself,
            },
            Incidents = DeskOperations.List(store, _switches),
            Actions = harness.Available.Select(a => new { a.Name, a.Description, Mode = harness.Mode(a.Name) }),
            Blocks = active,
            BlockingProblem = WhyNotBlocking(settings, firewall),
            // It is meant to work but does not.
            IsBlockingBroken = settings.Harness.Firewall.Enabled && firewall?.Problem is not null,
            Changes = undoable.Select(c => new { c.Id, c.Title, c.At }),
            HelperProblem = problem,
            latest.UpdateNotice,
        };
    }
}
