using System.Text;
using System.Text.Json;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Probes;

namespace Quibbon.Fleet;

/// <summary>The checks and actions of all servers in one list, each with the server as an extra parameter.</summary>
internal static class FleetOffers
{
    public const string ServerParameter = "server";

    public static List<Offer> Merge(IEnumerable<(string Server, IReadOnlyList<Offer> Offers)> servers) =>
        servers.SelectMany(s => s.Offers.Select(o => (s.Server, Offer: o))).GroupBy(o => o.Offer.Name).Select(group =>
        {
            var offers = group.ToList();
            List<Parameter> parameters = [new(ServerParameter, "The server", offers.Select(o => o.Server).ToList())];
            foreach (var parameter in offers.SelectMany(o => o.Offer.Parameters.Select(p => (o.Server, Parameter: p))).GroupBy(p => p.Parameter.Name))
            {
                var all = parameter.ToList();
                var choices = all.All(p => p.Parameter.Choices is not null) ? all.SelectMany(p => p.Parameter.Choices!).Distinct().ToList() : null;
                var description = Combine(all.Select(p => (p.Server, p.Parameter.Description)));
                // Each server checks its own choices again. This tells the AI which are whose.
                if (choices is not null && all.Any(p => p.Parameter.Choices!.Count != choices.Count))
                    description += $" ({string.Join("; ", all.Select(p => $"on {p.Server}: {string.Join(", ", p.Parameter.Choices!)}"))})";
                parameters.Add(new Parameter(parameter.Key, description, choices, all.Count == offers.Count && all.All(p => p.Parameter.Required)));
            }

            return new Offer(group.Key, Combine(offers.Select(o => (o.Server, o.Offer.Description))), parameters);
        }).ToList();

    private static string Combine(IEnumerable<(string Server, string Text)> texts)
    {
        var all = texts.ToList();
        return all.Select(t => t.Text).Distinct().Count() == 1 ? all[0].Text : string.Join(" ", all.Select(t => $"[{t.Server}] {t.Text}"));
    }

    /// <summary>Takes the server out of the arguments.</summary>
    public static (Member Server, Dictionary<string, string> Arguments) Split(HubPart part, IReadOnlyDictionary<string, string> arguments)
    {
        var rest = new Dictionary<string, string>(arguments);
        return rest.Remove(ServerParameter, out var name) && part.Find(name) is { } server ? (server, rest) : throw new RejectedException($"There is no server '{Text.OneLine(name ?? "", 60)}'.");
    }
}

/// <summary>The servers that one investigation has to do with. It finds no others, whatever it is asked for.</summary>
internal sealed class HubPart(Hub hub, Func<Member, bool> has)
{
    public IEnumerable<Member> Members => hub.Members.Where(m => has(m));

    /// <param name="client">Empty: what belongs to no client, so the servers of the team.</param>
    public static HubPart OfClient(Hub hub, string client) => new(hub, m => hub.ClientOf(m.Name) == client);

    /// <summary>What nobody asked for began with what one server said, so it is about that server and no other. A question is about the servers of one client, or of the team.</summary>
    public static HubPart Of(Hub hub, Incident incident) => incident.RuleKey is { } key ? new HubPart(hub, m => m.Name == OutsideWatch.ServerOf(key)) : OfClient(hub, incident.Client);

    public string GroupOf(Member member) => hub.GroupOf(member.Name);

    public Member? Find(string name) => hub.Find(name) is { } member && has(member) ? member : null;
}

internal sealed class FleetProbe(HubPart part, Offer offer) : IProbe
{
    public string Name => offer.Name;
    public string Description => offer.Description;
    public IReadOnlyList<Parameter> Parameters => offer.Parameters;

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var (server, rest) = FleetOffers.Split(part, arguments.ToDictionary());
        var response = await server.Server.CallAsync(new ServerRequest(ServerOperation.Check, Name) { Arguments = rest }, cancellation);
        return response.IsOk ? FleetHarness.Origin(server) + response.Read<string>() : throw FleetHarness.Failure(server, response);
    }
}

/// <summary>
/// The actions of the servers that let the hub manage them. It adds nothing and decides nothing: each request goes to the harness of the
/// server, with that server's limits, dry run and audit log. Nothing here ever runs without a person.
/// </summary>
internal sealed class FleetHarness(Hub hub, HubPart part) : IHarness
{
    private sealed class FleetAction(Offer offer) : IServerAction
    {
        public string Name => offer.Name;
        public string Description => offer.Description;
        public IReadOnlyList<Parameter> Parameters => offer.Parameters;
        public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation) => throw new NotSupportedException("The server plans its own actions.");
    }

    /// <summary>Each server says for itself whether it is a dry run.</summary>
    public bool DryRun => false;

    public IReadOnlyList<IServerAction> Available =>
        FleetOffers.Merge(part.Members.Where(m => m is { IsOnline: true, IsManaged: true }).Select(m => (m.Name, m.Summary!.Actions))).Select(o => new FleetAction(o)).ToList<IServerAction>();

    public ActionMode Mode(string action) => ActionMode.Ask;
    public bool TryTakeAutomaticRun(string action, IReadOnlyDictionary<string, string> arguments) => false;

    public async Task<ActionPreview> PlanAsync(string name, IReadOnlyDictionary<string, string> arguments, ActionContext context, CancellationToken cancellation)
    {
        var action = Available.FirstOrDefault(a => a.Name == name)
            ?? throw new RejectedException($"There is no action '{Text.OneLine(name, 60)}'. Actions: {string.Join(", ", Available.Select(a => a.Name))}.");
        var (server, rest) = FleetOffers.Split(part, Arguments.Check(action.Parameters, arguments).ToDictionary());
        var response = await server.Server.CallAsync(new ServerRequest(ServerOperation.Plan, name) { Arguments = rest, Evidence = EvidenceFor(server, context) }, cancellation);
        if (!response.IsOk) throw Failure(server, response) is RejectedException refused ? refused : new RejectedException($"{server.Name} cannot prepare it: {response.Message}");
        var preview = response.Read<ActionPreview>();
        return preview with { Preview = Prefix(server) + preview.Preview };
    }

    public async Task<ActionResult> ExecuteAsync(string name, IReadOnlyDictionary<string, string> arguments, string approvedPreview, ActionContext context, string approvedBy, CancellationToken cancellation)
    {
        try
        {
            var (server, rest) = FleetOffers.Split(part, arguments);
            if (!approvedPreview.StartsWith(Prefix(server), StringComparison.Ordinal)) return new ActionResult(false, "Not run: something else was approved.");
            var response = await server.Server.CallAsync(new ServerRequest(ServerOperation.Execute, name)
            {
                Arguments = rest, Evidence = EvidenceFor(server, context), Text = approvedPreview[Prefix(server).Length..], By = approvedBy,
            }, cancellation);
            return response.IsOk ? response.Read<ActionResult>()
                : new ActionResult(false, response.Status == ServerResponse.Lost ? $"{response.Message} The action may have run. Check {server.Name}." : $"Not run: {response.Message}");
        }
        catch (RejectedException e)
        {
            return new ActionResult(false, $"Not run: {e.Message}");
        }
        catch (JsonException)
        {
            return new ActionResult(false, "The server's answer cannot be read. The action may have run. Check the server.");
        }
    }

    /// <summary>The first line of what a check returned. The server writes only what comes after it.</summary>
    internal static string Origin(Member server) => $"Result of {server.Name}:\n";

    /// <summary>What the checks showed goes along with an action. It has log lines, and those of one client must not get to the server of another.</summary>
    private List<string> EvidenceFor(Member target, ActionContext context)
    {
        var client = hub.ClientOf(target.Name);
        var known = hub.Members.Where(m => hub.ClientOf(m.Name) == client).Select(Origin).ToList();
        return [.. context.Evidence.Where(e => known.Exists(o => IsFrom(e, o)))];

        // The desk may put one line of its own in front.
        static bool IsFrom(string evidence, string origin) => evidence.StartsWith(origin, StringComparison.Ordinal) || evidence.StartsWith(IncidentDesk.NoSuchParameter, StringComparison.Ordinal) && evidence.AsSpan(evidence.IndexOf('\n', StringComparison.Ordinal) + 1).StartsWith(origin, StringComparison.Ordinal);
    }

    internal static Exception Failure(Member server, ServerResponse response) => response.Status is 400 or 403
        ? new RejectedException($"{server.Name} refused: {response.Message}")
        : new IOException($"{server.Name}: {response.Message}");

    private static string Prefix(Member server) => $"On {server.Name}: ";
}

/// <summary>All servers of the hub as one: the investigations that go across servers.</summary>
public sealed class FleetLead(Hub hub, IncidentStore store, IncidentDesk desk, string llm) : IServer
{
    /// <summary>What the investigations of a hub consist of.</summary>
    public static IncidentDesk CreateDesk(Hub hub, IncidentStore store, Llm.ILanguageModel model, LlmSettings llm, IEnumerable<INotifier> notifiers, TimeProvider clock, Llm.TokenBook? tokens = null, Func<Incident, Llm.ILanguageModel?>? modelFor = null, Attacks.RulesFirst? rulesFirst = null)
    {
        var all = ScopeOf(hub, HubPart.OfClient(hub, ""));
        return new IncidentDesk(store, all.Probes, new FirstChecks(new Settings(), key => FirstChecksOf(hub, key)), all.Harness, model, llm, notifiers, clock, all.Subject, tokens: tokens, modelFor: modelFor, scopeOf: incident => ScopeOf(hub, HubPart.Of(hub, incident)), rulesFirst: rulesFirst);
    }

    /// <summary>What an investigation of a website begins with, as far as its server has it.</summary>
    private static List<(string, Dictionary<string, string>)> FirstChecksOf(Hub hub, string key)
    {
        var server = OutsideWatch.ServerOf(key);
        var offers = hub.Find(server) is { IsOnline: true, Summary: { } summary } ? summary.Checks : [];
        return new[] { RecentChangesProbe.CheckName, HistoryProbe.CheckName, PortsProbe.CheckName }.Where(c => offers.Any(o => o.Name == c)).Select(c => (c, new Dictionary<string, string> { [FleetOffers.ServerParameter] = server })).ToList();
    }

    private static Scope ScopeOf(Hub hub, HubPart part) => new(
        new ProbeCatalog(() => FleetOffers.Merge(part.Members.Where(m => m.IsOnline).Select(m => (m.Name, m.Summary!.Checks))).Select(o => new FleetProbe(part, o)).ToList<IProbe>()),
        new FleetHarness(hub, part), () => Describe(part));

    /// <summary>How many incidents of the hub need a person.</summary>
    public int Waiting => store.All.Count(i => i.State is IncidentState.WaitingForApproval or IncidentState.NeedsYou);

    public async Task<ServerResponse> CallAsync(ServerRequest request, CancellationToken cancellation) => request.Operation switch
    {
        ServerOperation.State => ServerResponse.Of(new
        {
            Server = "All servers",
            Llm = llm,
            Automations = Array.Empty<object>(),
            Blocks = Array.Empty<object>(),
            Actions = Array.Empty<object>(),
            Incidents = DeskOperations.List(store),
        }),
        ServerOperation.Ask when request.Name.Length > 0 && hub.IsForCustomers => new ServerResponse(403, Message: Hub.OnlyLooks),
        // The name is the client that the question is about. Without one, it is about the servers of the team.
        ServerOperation.Ask when request.Name.Length > 0 && hub.MembersOf(request.Name).Count == 0 => new ServerResponse(400, Message: "This client has no servers."),
        _ => await DeskOperations.CallAsync(desk, store, request, request.Operation == ServerOperation.Ask ? Overview(HubPart.OfClient(hub, request.Name)) : "", cancellation),
    };

    /// <summary>A question about the servers of the team.</summary>
    public Incident Ask(string question) => desk.Ask(question, Overview(HubPart.OfClient(hub, "")));

    private static string Describe(HubPart part) =>
        $"these servers: {string.Join(", ", part.Members.Select(m => $"{m.Name} ({(m.IsOnline ? $"{m.Summary!.System}{(m.IsManaged ? "" : ", you can look but not act")}" : "offline, so it cannot be checked")})"))}. " +
        "Every check and action needs the server it is for. Compare the servers, and say in the summary which one you mean";

    /// <summary>The state of these servers, which saves the AI a check on each.</summary>
    internal static string Overview(HubPart part)
    {
        var text = new StringBuilder();
        foreach (var member in part.Members)
        {
            text.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"== {member.Name}{(part.GroupOf(member) is { Length: > 0 } group ? $" (group {Text.OneLine(group, 40)})" : "")}{(member.IsOnline ? "" : $": OFFLINE, last seen {member.LastSeen:u}")}");
            if (member is not { IsOnline: true, Summary: { } summary }) continue;
            text.AppendLine(Text.Truncate(Text.Clean(summary.Overview), 3000).TrimEnd());
            foreach (var incident in summary.Open.Take(20)) text.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Open incident: {Text.OneLine(incident.Title, 200)} ({incident.State}){(incident.Diagnosis is { Length: > 0 } diagnosis ? $". The diagnosis on the server: {Text.OneLine(diagnosis, 600)}" : "")}");
        }

        return text.ToString();
    }
}
