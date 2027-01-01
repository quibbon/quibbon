using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.History;
using Quibbon.Incidents;
using Quibbon.Kits;
using Quibbon.Llm;
using Quibbon.Metrics;
using Quibbon.Owners;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Fleet;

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

    /// <summary>What runs here and could be watched.</summary>
    LookAround,

    /// <summary>The text is a <see cref="WatchedChange"/>.</summary>
    ChangeWatched,

    /// <summary>Something new on the server does not have to be watched.</summary>
    LeaveNew,

    /// <summary>The text is a <see cref="JobChange"/>. The answer is how the job reports.</summary>
    SaveJob,

    /// <summary>How the job reports. This contains its key, so a hub that may only look does not get it.</summary>
    ShowJob,
    RemoveJob,

    /// <summary>The text is for the AI. With the name of an incident, it is about that problem.</summary>
    AddNote,

    /// <summary>A note or a lesson of <see cref="Memory"/>.</summary>
    Forget,

    /// <summary>The text is a <see cref="MemoryFilter"/>.</summary>
    SearchMemory,

    /// <summary>The same. With <c>trial</c> as the name, it only says how much that is.</summary>
    CleanMemory,
    ExportMemory,

    /// <summary>The text is a <see cref="MemoryFile"/>. With <c>replace</c> as the name, what is here is forgotten.</summary>
    ImportMemory,

    /// <summary>Whether the LLM may use it. The text is <c>on</c> or <c>off</c>.</summary>
    SwitchMemory,

    /// <summary>Restore the backup with this name for a test soon.</summary>
    TestBackup,

    /// <summary>What changed on the server lately.</summary>
    Timeline,

    /// <summary>The measurements of the last weeks.</summary>
    Trends,

    /// <summary>What happened in the last 7 days, as <see cref="WeekLine"/>s.</summary>
    Week,

    /// <summary>Block the address behind the attack with this id.</summary>
    BlockAttacker,

    /// <summary>The same for the range around it.</summary>
    BlockRange,

    /// <summary>Close open problems without a fix. The text is a list of their ids, so that nothing is closed that a person did not see.</summary>
    Ignore,

    /// <summary>The same for what is over: take it off the list.</summary>
    Hide,

    /// <summary>The attacks of the last day, for the daily summary.</summary>
    AttackDay,

    /// <summary>Block clear attackers without asking, or not. The text is on or off.</summary>
    SwitchAutoBlock,

    /// <summary>Explain attacks without the LLM when the attacker surely got nothing, or not. The text is on or off.</summary>
    SwitchRulesFirst,

    /// <summary>The same for websites that are down.</summary>
    SwitchWebsiteRules,

    /// <summary>The name of an action. The text is ask, auto or off.</summary>
    ChooseMode,

    /// <summary>For a server that wants the signature of its owners: whose passkey counts there. The answer is a <see cref="PeopleAnswer"/>. With a
    /// <see cref="Owners.SignedPeople"/> as the text, this list counts from now on, if one of its owners signed it.</summary>
    People,

    /// <summary>Run the hardening test now.</summary>
    TestHardening,

    /// <summary>All problems and questions that are kept, with what was found about each. The state has only the latest.</summary>
    Incidents,
}

/// <param name="Version">Of the list that counts. 0: the server only knows those from the command that joined it.</param>
public sealed record PeopleAnswer(int Version);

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

    /// <summary>With <c>fleet.access</c> <c>owner</c>: the number of the <see cref="ToSign"/> that an owner signed, and the signature.</summary>
    public string Number { get; init; } = "";
    public OwnerSignature? Signature { get; init; }

    /// <summary>It was somebody of the client of the server, and nobody of the team. For the log of the client on the hub. The server is not told.</summary>
    [JsonIgnore]
    public bool IsOfClient { get; init; }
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

    /// <summary>Nothing was done yet: an owner has to sign it first. The answer is a <see cref="ToSign"/>.</summary>
    public const int NeedsSignature = 428;

    public bool IsOk => Status is 200 or 204;

    public static readonly ServerResponse Done = new(204);
    public static readonly ServerResponse BadRequest = new(400);
    public static readonly ServerResponse NotFound = new(404);
    public static readonly ServerResponse Conflict = new(409);

    public static ServerResponse Of<T>(T value) => new(200, JsonSerializer.Serialize(value, IncidentStore.Json));

    /// <exception cref="JsonException">It is something else, or nothing.</exception>
    public T Read<T>() => JsonSerializer.Deserialize<T>(Json ?? "", IncidentStore.Json) ?? throw new JsonException("The answer is empty.");

    /// <summary>As it is used after it came from another server.</summary>
    internal ServerResponse Checked() => Json is not null && Message is { Length: <= LongestMessage } ? this : this with { Json = Json ?? "", Message = Text.Truncate(Message ?? "", LongestMessage) };

    private const int LongestMessage = 4000;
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

    /// <summary>A website that is down, and the AI looks only if it stays so for some minutes.</summary>
    public bool MayEndSoon { get; init; }

    /// <summary>With <see cref="IsSilent"/>: it is part of the daily summary.</summary>
    public bool IsCollected { get; init; }

    public DateTimeOffset? OpenedAt { get; init; }
    public IdentifiedBy? IdentifiedBy { get; init; }

    /// <summary>See <see cref="AlertSwitches.TopicOf"/>. Empty: the server has an older Quibbon, which does not tell.</summary>
    public string Topic { get; init; } = "";
}

/// <summary>A check or an action, as a hub's AI sees it.</summary>
public sealed record Offer(string Name, string Description, IReadOnlyList<Parameter> Parameters);

/// <summary>A server in short, which a hub reads every few seconds.</summary>
/// <param name="Overview">The latest measurements in words, for the AI.</param>
/// <param name="AlertsItself">It has alerts of its own, so the hub stays quiet about its incidents.</param>
public sealed record ServerSummary(string Machine, string System, bool DryRun, double Cpu, double Memory, double FullestDisk, string Overview, bool AlertsItself, bool HubMayManage,
    IReadOnlyList<OpenIncident> Open, IReadOnlyList<Offer> Checks, IReadOnlyList<Offer> Actions)
{
    /// <summary>Of Quibbon. An open port makes it matter that every server is up to date.</summary>
    public string Version { get; init; } = "";

    /// <summary>The name of the operating system, with its version.</summary>
    public string Os { get; init; } = "";

    public DateTimeOffset? UpSince { get; init; }

    /// <summary>On the fullest disk.</summary>
    public long DiskFree { get; init; }

    /// <summary>Bytes per second. Null: the server has an older Quibbon, which does not tell.</summary>
    public double? NetworkIn { get; init; }

    public double? NetworkOut { get; init; }

    /// <summary>The CPU usage of the last hour, or as long as Quibbon runs, in a few steps.</summary>
    public IReadOnlyList<double> Trend { get; init; } = [];

    /// <summary>It does what the hub passes on only with the signature of one of its owners.</summary>
    public bool NeedsOwner { get; init; }

    /// <summary>It has questions for the LLM of the hub.</summary>
    public bool UsesHubLlm { get; init; }

    /// <summary>For the hub, which visits them from outside.</summary>
    public IReadOnlyList<Site> Websites { get; init; } = [];

    /// <summary>What the last automations found, for a server that has no Telegram of its own.</summary>
    public IReadOnlyList<AutomationReport> Reports { get; init; } = [];

    /// <summary>What its AI used. Null: an older Quibbon does not count.</summary>
    public Llm.TokenTotals? Tokens { get; init; }

    /// <summary>Who identified its problems. Null: an older Quibbon does not count.</summary>
    public ProblemTotals? Identified { get; init; }

    /// <summary>Why its Quibbon needs an update, or empty.</summary>
    public string UpdateNotice { get; init; } = "";

    /// <summary>A longer one is not read at all.</summary>
    internal const int LongestJson = 1024 * 1024;

    private const int MostOpen = 50, MostOffers = 200, MostParameters = 20, MostChoices = 1000, MostWebsites = 50, MostReports = 20, MostSteps = 200;

    /// <summary>
    /// What a hub keeps of it. Everything is there and of a sensible size after this, so nobody who uses it has to think of what else a server could send.
    /// </summary>
    /// <returns>Null when it is no summary.</returns>
    internal ServerSummary? Checked() => Open is null || Checks is null || Actions is null || Overview is null ? null : this with
    {
        Machine = Line(Machine, 200), System = Line(System, 200), Version = Line(Version, 40), Os = Line(Os, 200), Overview = Text.Truncate(Text.Clean(Overview), 20_000), UpdateNotice = Line(UpdateNotice, 1000),
        Open = [.. Open.Where(i => i is { Title: not null } && IsId(i.Id)).DistinctBy(i => i.Id).Take(MostOpen).Select(i => i with { Title = Line(i.Title, 500), Diagnosis = Text.Truncate(Text.Clean(i.Diagnosis ?? ""), 4000), Topic = Line(i.Topic, 40) })],
        Checks = Checked(Checks), Actions = Checked(Actions),
        Websites = [.. (Websites ?? []).Where(s => s is { Name: not null, Url: not null }).Select(s => s with { Name = Line(s.Name, 100) }).DistinctBy(s => s.Name).Take(MostWebsites)],
        Reports = [.. (Reports ?? []).Where(r => r is { Name: not null, Text: not null }).Take(MostReports).Select(r => r with { Name = Line(r.Name, 100), Text = Text.Truncate(Text.Clean(r.Text), 4000) })],
        Trend = [.. (Trend ?? []).Take(MostSteps)],
    };

    /// <summary>For the AI, and for the harness that asks a person.</summary>
    private static List<Offer> Checked(IReadOnlyList<Offer> offers) => [.. offers.Where(o => o is { Name: { Length: > 0 and <= 60 } }).DistinctBy(o => o.Name).Take(MostOffers).Select(o => new Offer(Text.Clean(o.Name), Text.Truncate(Text.Clean(o.Description ?? ""), 2000),
        [.. (o.Parameters ?? []).Where(p => p is { Name: { Length: > 0 and <= 60 } } && p.Name != FleetOffers.ServerParameter).DistinctBy(p => p.Name).Take(MostParameters)
            .Select(p => new Parameter(Text.Clean(p.Name), Text.Truncate(Text.Clean(p.Description ?? ""), 2000), p.Choices is null ? null : [.. p.Choices.Where(c => c is { Length: <= 1000 }).Take(MostChoices)], p.Required))]))];

    /// <summary>One word, because the hub keeps them in a list of words.</summary>
    private static bool IsId(string? id) => id is { Length: > 0 and <= 64 } && !id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static string Line(string? text, int most) => Text.OneLine(text ?? "", most);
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
            ServerOperation.Ask => usable ? ServerResponse.Of(desk.Ask(request.Text, overview, request.Name)) : ServerResponse.BadRequest,
            ServerOperation.Say => !usable ? ServerResponse.BadRequest : desk.Say(request.Name, request.Text) ? ServerResponse.Done : ServerResponse.Conflict,
            ServerOperation.Approve => await desk.ApproveAsync(request.Name, request.Proposal, request.By, cancellation) is { } result ? ServerResponse.Of(result) : ServerResponse.Conflict,
            ServerOperation.Ignore => Each(id => desk.Ignore(id, request.By)),
            ServerOperation.Hide => Each(desk.Hide),
            ServerOperation.BlockAttacker or ServerOperation.BlockRange => await desk.BlockAttackerAsync(request.Name, request.By, request.Operation == ServerOperation.BlockRange, cancellation) is { } blocked ? ServerResponse.Of(blocked) : ServerResponse.NotFound,
            ServerOperation.Decline => desk.Decline(request.Name, request.Proposal, request.By) ? ServerResponse.Done : ServerResponse.Conflict,
            _ => ServerResponse.BadRequest,
        };

        ServerResponse Each(Func<string, bool> change)
        {
            try
            {
                var ids = JsonSerializer.Deserialize<List<string?>>(request.Text) ?? [];
                return ids.OfType<string>().Take(MaxAtOnce).Select(change).ToList().Contains(true) ? ServerResponse.Done : ServerResponse.Conflict;
            }
            catch (JsonException)
            {
                return ServerResponse.BadRequest;
            }
        }
    }

    private const int MaxAtOnce = 500, MostLately = 50, MostDetails = 600;

    /// <summary>For the list on the dashboard.</summary>
    /// <param name="isAll">Also the older ones, and with words from inside each, so that a search finds an address that is not in the title.</param>
    public static object List(IncidentStore store, AlertSwitches? switches = null, bool isAll = false) =>
        // Automation runs that found nothing are reached through their automation.
        store.All.Where(i => !i.IsQuiet && !i.IsHidden).Take(isAll ? int.MaxValue : MostLately).Select(i => new { i.Id, i.Title, i.State, i.OpenedAt, i.ResolvedAt, i.IdentifiedBy, Severity = i.Diagnosis?.Severity, IsProblem = i.RuleKey is not null, IsAttack = i.RuleKey?.StartsWith(Attack.KeyPrefix, StringComparison.Ordinal) == true, Attacker = Attack.AddressOf(i.RuleKey), AttackerRange = Attack.RangeOf(i.RuleKey), i.IsIgnored, i.IsQuietNow, i.MayEndSoon, CanIgnore = true, IsSilent = switches?.IsSilent(i.RuleKey) == true, IsCollected = switches?.IsCollected(i.RuleKey) == true, CanBeSilent = switches is not null && i.RuleKey is { } key && AlertSwitches.CanBeSilent(key) && !switches.IsCollected(key), Topic = AlertSwitches.TopicOf(i.RuleKey), Details = isAll ? DetailsOf(i) : null });

    /// <summary>What the rule found, and the diagnosis.</summary>
    private static string DetailsOf(Incident incident) =>
        $"{Text.Truncate(incident.Entries.FirstOrDefault(e => e.Kind == EntryKind.Problem)?.Text ?? "", MostDetails)} {Text.Truncate(incident.Diagnosis?.Summary ?? "", MostDetails)}".Trim();
}

/// <summary>The server this Quibbon looks after.</summary>
public sealed partial class LocalServer(Settings settings, LatestSnapshot latest, IncidentStore store, IncidentDesk desk, ProbeCatalog probes, IHarness harness, IBlocks blocks, AutomationSchedule schedule, HubModel? hubModel = null, IChanges? changes = null, AlertSwitches? switches = null, IEnumerable<IAnnouncer>? announcers = null, IFirewall? firewall = null, IWatched? watched = null, WebsiteChecker? websites = null, Memory? memory = null, NewHere? news = null, JobBook? jobs = null, ITimeline? timeline = null, Trends? trends = null, AttackWatch? attacks = null, AutoBlock? autoBlock = null, Llm.TokenBook? tokens = null, RulesFirst? rulesFirst = null, ProblemBook? identified = null) : IServer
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
        var how = OperatingSystem.IsWindows() ? "set harness.firewall.enabled to true in quibbon.json and restart Quibbon" : "run sudo quibbon edit and set harness.firewall.enabled to true";
        return $"Blocking is switched off on this server, so attackers are reported but cannot be blocked. To switch it on, {(firewall?.Problem is null ? "" : OperatingSystem.IsWindows() ? "first switch on Windows Firewall, then " : "first install iptables (on Debian and Ubuntu: sudo apt install iptables), then ")}{how}.";
    }

    /// <summary>With <see cref="ServerOperation.NextQuestion"/>: what the hub's LLM can hold. Older hubs do not send it.</summary>
    internal const string ContextTokens = "contextTokens";

    /// <summary>With <see cref="ServerOperation.Answer"/>: what the answer cost. Older hubs do not send it.</summary>
    private const string InputTokens = "inputTokens", OutputTokens = "outputTokens";

    internal static Dictionary<string, string> Write(TokenUse? use) => use is null ? []
        : new() { [InputTokens] = use.Input.ToString(CultureInfo.InvariantCulture), [OutputTokens] = use.Output.ToString(CultureInfo.InvariantCulture) };

    private static TokenUse? ReadUse(Dictionary<string, string> arguments) => Number(arguments, InputTokens) is var input and > 0 ? new TokenUse(input, Number(arguments, OutputTokens)) : null;

    private static int Number(Dictionary<string, string> arguments, string name) => int.TryParse(arguments.GetValueOrDefault(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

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
                    return changes is not null && await changes.UndoAsync(request.Name, request.By, cancellation) ? ServerResponse.Done : ServerResponse.NotFound;
                case ServerOperation.NextQuestion or ServerOperation.Answer when hubModel is null:
                    return ServerResponse.BadRequest with { Message = "This server does not use the LLM of the hub." };
                case ServerOperation.NextQuestion:
                    return await hubModel.NextAsync(request.Text, Number(request.Arguments, ContextTokens), QuestionPatience, cancellation) is { } question ? ServerResponse.Of(question) : ServerResponse.Done;
                case ServerOperation.Answer:
                    return hubModel.Give(request.Name, request.Text, request.Failed, ReadUse(request.Arguments)) ? ServerResponse.Done : ServerResponse.NotFound;
                case ServerOperation.AddNote or ServerOperation.Forget or ServerOperation.SearchMemory or ServerOperation.CleanMemory or ServerOperation.ExportMemory or ServerOperation.ImportMemory or ServerOperation.SwitchMemory when memory is null:
                    return ServerResponse.BadRequest;
                case ServerOperation.AddNote:
                    if (request.Name.Length > 0 && store.Find(request.Name) is null) return ServerResponse.NotFound;
                    var note = memory.AddNote(request.Text, store.Find(request.Name), request.By, DateTimeOffset.UtcNow);
                    foreach (var announcer in announcers ?? []) announcer.Announce($"🟢 New note for the AI, by {request.By}: {note.Text}", quiet: true);
                    return ServerResponse.Done;
                case ServerOperation.Forget:
                    if (memory.Forget(request.Name) is not { } forgotten) return ServerResponse.NotFound;
                    foreach (var announcer in announcers ?? []) announcer.Announce($"🟠 Taken out of the memory, by {request.By}: {Text.OneLine(forgotten, 200)}", quiet: true);
                    return ServerResponse.Done;
                case ServerOperation.SwitchMemory:
                    if (request.Text is not (On or Off)) return ServerResponse.BadRequest;
                    memory.SwitchForAi(request.Text == On);
                    TellOfMemory($"the AI {(memory.IsForAi ? "uses it again" : "does not use it any more")}", request.By);
                    return ServerResponse.Done;
                case ServerOperation.SearchMemory:
                    return ServerResponse.Of(ViewOf(memory.Store.Search(ReadFilter(request.Text)), MostFound));
                case ServerOperation.CleanMemory:
                    var gone = request.Name == Trial ? memory.Store.Search(ReadFilter(request.Text)) : memory.Store.Clean(ReadFilter(request.Text));
                    if (request.Name != Trial && gone.Notes.Count + gone.Lessons.Count > 0) TellOfMemory($"{gone.Notes.Count} notes and what helped against {gone.Lessons.Count} problems were deleted", request.By);
                    return ServerResponse.Of(new { Notes = gone.Notes.Count, Lessons = gone.Lessons.Count });
                case ServerOperation.ExportMemory:
                    return ServerResponse.Of(memory.Store.Export(Environment.MachineName, DateTimeOffset.UtcNow));
                case ServerOperation.ImportMemory:
                    var imported = memory.Store.Import(ReadMemory(request.Text), request.Name == Replace, DateTimeOffset.UtcNow);
                    TellOfMemory($"{imported.Notes} notes and what helped against {imported.Lessons} problems were imported{(request.Name == Replace ? ", in place of all that was there" : "")}", request.By);
                    return ServerResponse.Of(imported);
                case ServerOperation.LookAround or ServerOperation.ChangeWatched or ServerOperation.TestBackup when watched is null || websites is null:
                    return ServerResponse.BadRequest;
                case ServerOperation.LookAround:
                    return ServerResponse.Of(await LookAroundAsync(watched, websites, cancellation));
                case ServerOperation.TestBackup:
                    await watched.TestBackupAsync(request.Name, request.By, cancellation);
                    return ServerResponse.Done;
                case ServerOperation.ChangeWatched:
                    return await ChangeWatchedAsync(watched, websites, ReadChange(request.Text), request.By, cancellation);
                case ServerOperation.Timeline when timeline is not null && settings.Monitor.Changes.Enabled:
                    return ServerResponse.Of((await timeline.ReadAsync(fresh: false, cancellation)).Reverse().Select(e => new { e.At, e.LastAt, e.Kind, e.Title, e.Times, Items = e.Items.Take(MostItems), Total = e.Items.Count }));
                case ServerOperation.Timeline:
                    return ServerResponse.NotFound;
                case ServerOperation.Incidents:
                    return ServerResponse.Of(DeskOperations.List(store, _switches, isAll: true));
                case ServerOperation.Trends:
                    return trends is null ? ServerResponse.NotFound : ServerResponse.Of(trends.Hours.Select(h => h with { Cpu = Math.Round(h.Cpu, 1), HighestCpu = Math.Round(h.HighestCpu, 1), Memory = Math.Round(h.Memory, 1), NetworkIn = Math.Round(h.NetworkIn), NetworkOut = Math.Round(h.NetworkOut), Websites = h.Websites.ToDictionary(w => w.Key, w => w.Value with { Ms = Math.Round(w.Value.Ms) }) }));
                case ServerOperation.Week:
                    var events = timeline is not null && settings.Monitor.Changes.Enabled ? await timeline.ReadAsync(fresh: false, cancellation) : [];
                    return ServerResponse.Of(Week.Of(store.All, _switches.IsSilent, harness.DryRun, events, trends, latest.UpdateNotice, DateTimeOffset.UtcNow));
                case ServerOperation.SwitchAutoBlock:
                    if (autoBlock is null || request.Text is not (On or Off)) return ServerResponse.BadRequest;
                    autoBlock.Switch(request.Text == On);
                    foreach (var announcer in announcers ?? []) announcer.Announce($"🟢 Clear attackers are {(autoBlock.IsOn ? "now blocked for 24 hours without asking" : "no longer blocked without asking")}, changed by {request.By}.", quiet: true);
                    return ServerResponse.Done;
                case ServerOperation.SwitchRulesFirst:
                    if (rulesFirst is null || request.Text is not (On or Off)) return ServerResponse.BadRequest;
                    rulesFirst.Switch(request.Text == On);
                    return ServerResponse.Done;
                case ServerOperation.SwitchWebsiteRules:
                    if (rulesFirst is null || request.Text is not (On or Off)) return ServerResponse.BadRequest;
                    rulesFirst.SwitchForWebsites(request.Text == On);
                    return ServerResponse.Done;
                case ServerOperation.TestHardening:
                    var tested = await probes.RunAsync(HardeningProbe.CheckName, new Dictionary<string, string>(), cancellation);
                    return tested.StartsWith(ProbeCatalog.Failed, StringComparison.Ordinal) ? new ServerResponse(500, Message: tested) : ServerResponse.Done;
                case ServerOperation.ChooseMode:
                    return ChooseMode(request);
                case ServerOperation.AttackDay:
                    return ServerResponse.Of(AttackDay.Of(store.All, _switches, DateTimeOffset.UtcNow));
                case ServerOperation.LeaveNew:
                    return news?.Close(request.Name) == true ? ServerResponse.Done : ServerResponse.NotFound;
                case ServerOperation.SaveJob or ServerOperation.ShowJob or ServerOperation.RemoveJob when jobs is null:
                    return ServerResponse.BadRequest;
                case ServerOperation.SaveJob or ServerOperation.RemoveJob when !settings.Monitor.ChangeOnDashboard:
                    return ServerResponse.BadRequest with { Message = "The settings file does not allow this (monitor.changeOnDashboard)." };
                case ServerOperation.SaveJob:
                    var job = jobs.Save(ReadJob(request.Text));
                    foreach (var announcer in announcers ?? []) announcer.Announce($"🟢 Job {job.Name} should report every {JobWatch.Describe(TimeSpan.FromMinutes(job.EveryMinutes))}, by {request.By}", quiet: true);
                    return ServerResponse.Of(HowToReport(job));
                case ServerOperation.ShowJob:
                    return jobs.All.FirstOrDefault(j => j.Id == request.Name) is { } shown ? ServerResponse.Of(HowToReport(shown)) : ServerResponse.NotFound;
                case ServerOperation.RemoveJob:
                    if (jobs.Remove(request.Name) is not { } removed) return ServerResponse.NotFound;
                    // Somebody who wants to stay unnoticed could take it off the list first.
                    foreach (var announcer in announcers ?? []) announcer.Announce($"🟠 Job {removed.Name} no longer has to report, by {request.By}");
                    return ServerResponse.Done;
                default:
                    return await DeskOperations.CallAsync(desk, store, request, "", cancellation);
            }
        }
        catch (RejectedException e)
        {
            return ServerResponse.BadRequest with { Message = e.Message };
        }
        catch (Exception e) when (e is ActionFailedException or Platform.ProcessFailedException or Helper.HelperException or IOException)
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

    internal const string Trial = "trial";
    private const string Replace = "replace";
    private const int MostShown = 50, MostFound = 200;

    private static MemoryFilter ReadFilter(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<MemoryFilter>(json, IncidentStore.Json) is { Kind: "" or MemoryFilter.NotesOnly or MemoryFilter.LessonsOnly, Text.Length: <= 200 } filter ? filter : throw new RejectedException("The search is not complete.");
        }
        catch (JsonException)
        {
            throw new RejectedException("The search cannot be read.");
        }
    }

    private static MemoryFile ReadMemory(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<MemoryFile>(json, IncidentStore.Json) ?? throw new RejectedException("The file is empty.");
        }
        catch (JsonException)
        {
            throw new RejectedException("This file is not a memory that Quibbon exported.");
        }
    }

    /// <summary>What the AI starts from has changed, and somebody else may have done it.</summary>
    private void TellOfMemory(string what, string by)
    {
        foreach (var announcer in announcers ?? []) announcer.Announce($"🟠 Memory: {what}, by {by}");
    }

    private static object ViewOf(MemoryContent content, int most, bool isForAi = true) => new
    {
        IsForAi = isForAi,
        content.Notes,
        Lessons = content.Lessons.Take(most).Select(l => new { l.Key, l.Title, l.Times, l.Unaided, l.LastAt, Fixes = l.Fixes.Reverse().Select(f => new { f.Preview, f.Helped, f.Failed }) }),
        Total = content.Lessons.Count,
    };

    private static JobChange ReadJob(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<JobChange>(json, IncidentStore.Json) is { Id: not null, Name: not null } change ? change : throw new RejectedException("The job is not complete.");
        }
        catch (JsonException)
        {
            throw new RejectedException("The job cannot be read.");
        }
    }

    /// <summary>What to put after the program, for the operating system of this server.</summary>
    private object HowToReport(Job job)
    {
        var url = $"{settings.Dashboard.Url.Split(';')[0].TrimEnd('/')}/job/{job.Key}";
        // A few tries more, because Quibbon may just be restarting after an update.
        var command = OperatingSystem.IsWindows() ? $"curl.exe -fsS -m 10 --retry 5 --retry-delay 30 --retry-connrefused {url}/$LASTEXITCODE" : $"curl -fsS -m 10 --retry 5 --retry-delay 30 --retry-connrefused {url}/$?";
        return new
        {
            job.Id, job.Name, Command = command,
            Example = OperatingSystem.IsWindows() ? $"C:\\scripts\\backup.exe; {command}" : $"0 2 * * * /usr/local/bin/backup.sh; {command}",
        };
    }

    private static WatchedChange ReadChange(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WatchedChange>(json, IncidentStore.Json) is { IsComplete: true } change ? change : throw new RejectedException("The change is not complete.");
        }
        catch (JsonException)
        {
            throw new RejectedException("The change cannot be read.");
        }
    }

    /// <summary>What the scan found. The helper does not go out on the network, so the websites are visited from here.</summary>
    private async Task<object> LookAroundAsync(IWatched watched, WebsiteChecker websites, CancellationToken cancellation)
    {
        var found = await watched.LookAsync(cancellation);
        var known = settings.Monitor.KnownWebsites().Select(w => Uri.TryCreate(w.Url, UriKind.Absolute, out var url) ? url.Host : "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visited = await Task.WhenAll(found.Hosts.Where(h => !known.Contains(h)).Take(MostVisits).Select(async h => (Host: h, Visit: await VisitAsync(websites, new WebsiteSettings { Name = h, Url = $"https://{h}/" }, cancellation))));
        var others = found.WithoutKnown(settings);
        return new
        {
            found.Services, others.Others, found.Notes, found.WebLogs, found.AttackGuard, Kits = others.Kits.Select(k => new { k.Name, Title = KitTitle(k.Kit) }), Backups = others.Backups.Select(b => new { b.Backup, b.Text, b.IsRecent }),
            Websites = visited.Select(v => new { Name = v.Host, Url = $"https://{v.Host}/", v.Visit.Works, v.Visit.Text, Service = found.WebServer ?? "" }),
        };
    }

    private const int MostVisits = 50, MostItems = 60;

    private static async Task<(bool Works, string Text)> VisitAsync(WebsiteChecker websites, WebsiteSettings site, CancellationToken cancellation)
    {
        try
        {
            var status = await websites.CheckAsync(site, cancellation);
            return status.Up ? (true, $"answers with status {status.StatusCode} in {status.LatencyMs} ms") : (false, status.Error is { } error ? $"does not work: {Text.OneLine(error, 200)}" : $"answers with status {status.StatusCode}");
        }
        catch (NotCheckedException e)
        {
            return (false, $"could not be visited: {Text.OneLine(e.Message, 200)}");
        }
    }

    /// <summary>First everything is tried. Only what works is added without asking again.</summary>
    private async Task<ServerResponse> ChangeWatchedAsync(IWatched watched, WebsiteChecker websites, WatchedChange change, string by, CancellationToken cancellation)
    {
        var trial = await watched.ChangeAsync(change with { IsTrial = true }, by, cancellation);
        var visits = await Task.WhenAll(change.Websites.Take(MostVisits).Select(async w => (w.Name, Visit: await VisitAsync(websites, new WebsiteSettings { Name = w.Name, Url = w.Url.Trim(), Contains = w.Contains.Trim() }, cancellation))));
        var certificates = await Task.WhenAll(change.Certificates.Take(MostVisits).Select(c => ReadCertificateAsync(c.Trim(), cancellation)));
        List<string> doubts = [.. trial.Doubts, .. certificates.Where(c => !c.Works).Select(c => c.Text), .. visits.Where(v => !v.Visit.Works).Select(v => $"The website {v.Name} {v.Visit.Text}.")];
        if (change.IsTrial || (doubts.Count > 0 && !change.Anyway)) return doubts.Count == 0 ? ServerResponse.Of(new { trial.Lines }) : ServerResponse.Conflict with { Message = string.Join(' ', doubts) };

        var before = settings.Attacks.Enabled ? settings.Attacks.Logs : null;
        await watched.ChangeAsync(change with { Anyway = true }, by, cancellation);
        // Somebody who wants to stay unnoticed could take things off the list first.
        Tell("no longer watched", [.. change.Remove.Where(k => !k.StartsWith(WatchedChange.OfDisk, StringComparison.Ordinal)).Select(Named), .. change.Disks.Where(d => !d.Enabled).Select(d => $"disk {d.Path}")], quiet: false);
        if (change.Attacks is { On: false } && before is not null) Tell("no longer watched", ["attacks"], quiet: false);
        if (change.Attacks is { On: true } wanted)
        {
            Tell("no longer watched for attacks", (before ?? []).Except(wanted.Logs), quiet: false);
            Tell("now watched for attacks", [.. before is null ? ["logins"] : (List<string>)[], .. wanted.Logs.Except(before ?? [])], quiet: true);
        }

        Tell("other limits", [.. change.Disks.Where(d => d.Enabled).Select(d => $"disk {d.Path}, {DiskLimit(d.Percent, d.FreeGb)}"), .. change.Remove.Where(k => k.StartsWith(WatchedChange.OfDisk, StringComparison.Ordinal)).Select(k => $"disk {WatchedChange.NameOf(k)}, as in the settings file")], quiet: false);
        Tell("now watched", [.. change.Services, .. change.Websites.Select(w => w.Name), .. change.Kits, .. change.Certificates.Select(c => $"certificate of {c}"), .. change.Backups.Select(b => $"backup {b.Name}"), .. change.Restore.Select(Named)], quiet: true);
        foreach (var key in (List<string>)[.. change.Services.Select(n => WatchedChange.OfService + n), .. change.Websites.Select(n => WatchedChange.OfWebsite + n.Name), .. change.Kits.Select(n => WatchedChange.OfKit + n), .. change.Backups.Select(n => WatchedChange.OfBackup + n.Name)]) news?.Close(key);
        return ServerResponse.Of(new { Lines = (List<string>)[.. trial.Lines, .. certificates.Where(c => c.Works).Select(c => c.Text), .. visits.Where(v => v.Visit.Works).Select(v => $"The website {v.Name} {v.Visit.Text}.")] });

        void Tell(string what, IEnumerable<string> names, bool quiet)
        {
            var list = string.Join(", ", names.Select(n => ServiceNames.IsContainer(n) ? $"{ServiceNames.Plain(n)} (container)" : n));
            if (list.Length == 0) return;
            foreach (var announcer in announcers ?? []) announcer.Announce($"{(quiet ? "🟢" : "🟠")} {char.ToUpperInvariant(what[0])}{what[1..]}, changed by {by}: {Text.OneLine(list, 1000)}", quiet);
        }
    }

    private static string Named(string key) => key.StartsWith(WatchedChange.OfCertificate, StringComparison.Ordinal) ? $"certificate of {WatchedChange.NameOf(key)}"
        : key.StartsWith(WatchedChange.OfBackup, StringComparison.Ordinal) ? $"backup {WatchedChange.NameOf(key)}" : WatchedChange.NameOf(key);

    private string DiskLimit(double? percent, double? freeGb)
    {
        var most = string.Create(CultureInfo.InvariantCulture, $"at {percent ?? settings.Monitor.Disk.Percent:0.#} %");
        var least = string.Create(CultureInfo.InvariantCulture, $"with less than {freeGb:0.#} GB free");
        return $"warns {(freeGb is null ? most : percent is null ? least : $"{most} or {least}")}";
    }

    private async Task<(bool Works, string Text)> ReadCertificateAsync(string host, CancellationToken cancellation)
    {
        // The helper says in better words what is wrong with it.
        if (!Uri.TryCreate($"https://{host}/", UriKind.Absolute, out _)) return (true, "");
        try
        {
            var reading = await new CertificateWatch(new WebsiteSettings { Name = host, Url = $"https://{host}/" }, settings.Monitor.Certificates, TimeProvider.System).ReadAsync(cancellation);
            return (reading.Findings.Count == 0, $"{reading.Lines[0]}.");
        }
        catch (ProcessFailedException e)
        {
            return (false, $"The certificate of {host} could not be read: {Text.OneLine(e.Message, 200)}");
        }
    }

    private static string KitTitle(string kit) => KitFiles.BuiltIn.FirstOrDefault(k => k.Name == kit)?.Title ?? kit;

    /// <summary>The disks that are there, and those that should be.</summary>
    private IEnumerable<object> Disks()
    {
        var monitor = settings.Monitor;
        var seen = latest.Current?.Machine.Disks ?? [];
        foreach (var name in seen.Select(d => d.Name).Concat(monitor.Disks.Where(d => !seen.Any(s => d.Is(s.Name))).Select(d => d.Path)))
        {
            var own = monitor.Disks.Find(d => d.Is(name));
            yield return new
            {
                Name = name, IsOn = own?.Enabled ?? monitor.Disk.Enabled, own?.Percent, own?.FreeGb, Required = own?.Required ?? false, Limit = DiskLimit(own?.Percent, own?.FreeGb),
                Usual = monitor.Disk.Percent, IsChosen = monitor.IsChosenDisk(name), Used = seen.FirstOrDefault(d => d.Name == name)?.UsedPercent, Free = seen.FirstOrDefault(d => d.Name == name)?.FreeBytes,
            };
        }
    }

    /// <summary>What is on the list, with what the settings file names and somebody removed.</summary>
    private object? Watched()
    {
        if (watched is null) return null;
        var (monitor, choices) = (settings.Monitor, watched.Choices);
        return new
        {
            MayChange = monitor.ChangeOnDashboard, choices.IsChosen,
            Services = monitor.Services.Select(s => new { Name = s, IsAdded = monitor.IsAddedService(s) }),
            Websites = monitor.Websites.Select(w => new { w.Name, w.Url, IsAdded = monitor.IsAddedWebsite(w.Name) }),
            choices.Off, choices.Hidden,
            Disks = Disks(),
            Kits = settings.AllKitPlaces().Select(p => new { p.Name, p.Kit.Title, CanRestore = p.Kit.Restore is not null && p.Use.In.Length > 0, IsAdded = settings.AddedKitPlaces().Contains(p) }),
            Certificates = monitor.Certificates.Enabled ? monitor.CertificateSites().Select(c => new { c.Name, IsAdded = choices.Certificates.Contains(c.Name) }) : null,
            Backups = monitor.Backups.Select(b => new { b.Name, b.Path, b.Files, b.MaxAgeHours, HasTest = b.Test is not null, IsAdded = choices.Backups.Any(c => c.Name == b.Name) }),
            // What was chosen here for the attacks is in the list below.
            Logs = settings.Diagnostics.Logs.Where(l => !settings.Diagnostics.IsAddedLog(l.Name)).Select(l => l.Name),
            Attacks = new { IsOn = settings.Attacks.Enabled, settings.Attacks.Logs, Problem = settings.Attacks.Enabled ? Text.OneLine(attacks?.Problem ?? "", 300) : "" },
            // Without the keys: this also goes to hubs that may only look, and to phones.
            Jobs = jobs?.All.Select(j => new { j.Id, j.Name, j.EveryMinutes, j.LateMinutes, j.LastAt, j.LastCode, j.HasFailed, IsLate = DateTimeOffset.UtcNow > j.DueAt }),
            New = (news?.Open ?? []).Where(n => monitor.ChangeOnDashboard),
        };
    }

    /// <param name="name">A topic, a problem that is silent now, or the id of an incident, which stands for its problem.</param>
    private ServerResponse SwitchAlerts(string name, bool on, string by)
    {
        var (what, done) = AlertSwitches.Topics.FirstOrDefault(t => t.Id == name) is { } topic ? (topic.Title, _switches.SwitchTopic(name, on))
            : name == AlertSwitches.AtOnce ? (AlertSwitches.AtOnceTitle, _switches.SwitchTopic(name, on))
            : on && _switches.Problems.TryGetValue(name, out var title) ? (title, _switches.SwitchProblem(name, title, on))
            : store.Find(name) is { RuleKey: { } key } incident ? (incident.Title, _switches.SwitchProblem(key, incident.Title, on)) : ("", false);
        if (!done) return ServerResponse.NotFound;
        // Somebody who wants to stay unnoticed could switch them off first.
        foreach (var announcer in announcers ?? []) announcer.Announce($"{(on ? "🟢" : "🟠")} Messages about this are switched {(on ? "on" : "off")}, by {by}: {what}", quiet: on);
        return ServerResponse.Done;
    }

    private ServerResponse ChooseMode(ServerRequest request)
    {
        ActionMode? wanted = request.Text switch { "ask" => ActionMode.Ask, "auto" => ActionMode.Auto, "off" => ActionMode.Off, _ => null };
        if (wanted is not { } mode) return ServerResponse.BadRequest;
        if (harness.Choices.Any(c => c.Name == request.Name && c.Mode == mode && !c.IsFixed)) return ServerResponse.Done;
        harness.Choose(request.Name, mode, request.By);
        var what = mode switch { ActionMode.Auto => "now runs without asking", ActionMode.Off => "is switched off", _ => "now asks first" };
        foreach (var announcer in announcers ?? []) announcer.Announce($"{(mode == ActionMode.Auto ? "🟠" : "🟢")} The action {request.Name} {what}, changed by {request.By}.", quiet: mode != ActionMode.Auto);
        return ServerResponse.Done;
    }

    /// <summary>Any command at all is approved on this server only, unless its settings say otherwise.</summary>
    private bool IsClosedToHub(string action) => action == AnyCommandAction.ActionName && (settings.Fleet.NeedsOwner || !settings.Harness.AnyCommand.AllowFromHub);

    /// <returns>Why the hub may not ask for this, or null.</returns>
    public string? RefusalForHub(ServerRequest request) => request.Operation switch
    {
        ServerOperation.Plan or ServerOperation.Execute => IsClosedToHub(request.Name),
        ServerOperation.ChooseMode => settings.Fleet.NeedsOwner && IsClosedToHub(request.Name),
        ServerOperation.Approve => store.Find(request.Name)?.Proposals.FirstOrDefault(p => p.Id == request.Proposal) is { } proposal && IsClosedToHub(proposal.Action),
        _ => false,
    } ? "A command that is not one of the listed actions can only be approved on the server's own dashboard or in its own Telegram chat (harness.anyCommand.allowFromHub)." : null;

    public ServerSummary Summary()
    {
        var machine = latest.Current?.Machine;
        return new ServerSummary(Environment.MachineName, OperatingSystem.IsWindows() ? "Windows" : "Linux", harness.DryRun,
            machine?.CpuPercent ?? 0, machine?.MemoryPercent ?? 0, machine?.Disks.Select(d => d.UsedPercent).DefaultIfEmpty().Max() ?? 0, latest.Overview, settings.AlertsItself, settings.Fleet.Access == "manage",
            store.All.Where(i => i.State is not (IncidentState.Resolved or IncidentState.Answered)).Take(50).Select(i => new OpenIncident(i.Id, i.Title, i.State, i.Diagnosis is { } d ? $"{d.Summary} Cause: {d.Cause}" : "") { IsSilent = _switches.IsSilent(i.RuleKey), CanBeSilent = i.RuleKey is { } key && AlertSwitches.CanBeSilent(key) && !_switches.IsCollected(key), IsCollected = _switches.IsCollected(i.RuleKey), OpenedAt = i.OpenedAt, IdentifiedBy = i.IdentifiedBy, MayEndSoon = i.MayEndSoon, Topic = AlertSwitches.TopicOf(i.RuleKey) }).ToList(),
            probes.All.Select(p => new Offer(p.Name, p.Description, p.Parameters)).ToList(),
            harness.Available.Where(a => !IsClosedToHub(a.Name)).Select(a => new Offer(a.Name, a.Description, a.Parameters)).ToList())
        {
            Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, UpSince = _upSince, NeedsOwner = settings.Fleet.NeedsOwner,
            DiskFree = machine?.Disks.MaxBy(d => d.UsedPercent)?.FreeBytes ?? 0, NetworkIn = machine?.NetworkInBytesPerSecond, NetworkOut = machine?.NetworkOutBytesPerSecond,
            Trend = latest.CpuTrend(TrendSteps),
            Tokens = tokens?.Totals, Identified = identified?.Totals, Version = Version, UsesHubLlm = hubModel is not null, UpdateNotice = latest.UpdateNotice,
            // One with proposals is among the open incidents.
            Reports = [.. new[] { latest.Restart, latest.News }.OfType<AutomationReport>(), .. store.All.Where(i => i is { Automation: not null, State: IncidentState.Answered, Proposals.IsEmpty: true, Diagnosis: not null } && (i.Reports || !i.IsQuiet)).Take(5)
                .Select(i => new AutomationReport(i.Title, i.Entries.First(e => e.Kind == EntryKind.Diagnosis).At, i.Diagnosis!.Summary, i.IsQuiet))],
            Websites = settings.Monitor.Websites.Select(w => (Set: w, Now: latest.Current?.Websites.FirstOrDefault(s => s.Name == w.Name))).Select(w => new Site(w.Set.Name, w.Set.Url, w.Set.DownMinutes, w.Now?.Up) { IsElsewhere = w.Now?.IsElsewhere }).ToList(),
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
            // For who writes a task: the LLM can look at nothing else by name.
            Readable = new { Logs = settings.Diagnostics.Logs.Select(l => l.Name), Services = settings.Monitor.Services.Select(ServiceNames.Plain) },
            AiProblem = settings.LlmProvider == "none" ? "No AI is set up on this server, so a task in your own words cannot run."
                : hubModel?.AwaySince is not null ? "This server uses the AI of its hub, which it cannot reach now. Until it can, a task in your own words does not run." : "",
            Alerts = new
            {
                Topics = AlertSwitches.Topics.Select(t => new { t.Id, t.Title, IsOn = _switches.IsOn(t) }).Append(new { Id = AlertSwitches.AtOnce, Title = AlertSwitches.AtOnceTitle, IsOn = _switches.AttacksAtOnce }),
                Problems = _switches.Problems.Select(p => new { Id = p.Key, Title = p.Value }),
                // Without a channel, there are no messages at all.
                settings.AlertsItself,
            },
            Watched = Watched(),
            HasTrends = trends is not null,
            HasTimeline = settings.Monitor.Changes.Enabled,
            Memory = memory is null ? null : ViewOf(memory.Store.Content, MostShown, memory.IsForAi),
            Incidents = DeskOperations.List(store, _switches),
            HasAllIncidents = true,
            Actions = harness.Available.Select(a => new { a.Name, a.Description, Mode = harness.Mode(a.Name) }),
            // Apart from the actions, because an older hub shows each of those as one that is on.
            harness.Choices,
            Blocks = active,
            BlockingProblem = WhyNotBlocking(settings, firewall),
            BlocksByItself = autoBlock?.IsOn,
            RulesFirst = rulesFirst?.IsOn,
            WebsiteRules = rulesFirst?.IsOnForWebsites,
            // It is meant to work but does not.
            IsBlockingBroken = settings.Harness.Firewall.Enabled && firewall?.Problem is not null,
            Changes = undoable.Select(c => new { c.Id, c.Title, c.At }),
            HelperProblem = problem,
            latest.UpdateNotice,
        };
    }
}
