using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Quibbon.Accounts;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Updates;

namespace Quibbon.Fleet;

/// <summary>One server that a hub knows.</summary>
/// <param name="peer">Null for the server the hub itself runs on.</param>
public sealed class Member(string name, IServer server, Peer? peer = null) : IDisposable
{
    private readonly CancellationTokenSource _removed = new();

    public string Name => name;
    public Peer? Peer => peer;

    /// <summary>Cancelled when the server is removed from the hub.</summary>
    public CancellationToken Removed => _removed.Token;

    /// <summary>Why the hub cannot reach it.</summary>
    public string Problem { get; set; } = "";
    public IServer Server => server;
    public ServerSummary? Summary { get; set; }
    public DateTimeOffset LastSeen { get; set; }

    /// <summary>Its websites, seen from the hub.</summary>
    public IReadOnlyList<OutsideStatus> Outside { get; set; } = [];
    public bool IsOnline => server is not RemoteServer { IsConnected: false } && Summary is not null;

    /// <summary>Whether the hub may do more than look.</summary>
    public bool IsManaged => !NeedsOwner && (server is not RemoteServer || Summary is { HubMayManage: true });

    /// <summary>Whether it wants the signature of one of its owners for whatever changes something, which the hub can only pass on.</summary>
    public bool NeedsOwner => server is not LocalServer && Summary is { NeedsOwner: true };

    /// <summary>Ends its connection for good.</summary>
    public void Dispose()
    {
        // The source holds no handle, and whoever still uses its token must not find it disposed.
        _removed.Cancel();
        (server as RemoteServer)?.Remove();
    }
}

/// <summary>The servers of a hub, with the id of each one's key.</summary>
public sealed partial class Hub
{
    /// <summary>The server the hub itself runs on.</summary>
    public const string Local = "local";

    /// <summary>All servers together, on the dashboard.</summary>
    public const string All = "fleet";

    private sealed record Registration(string Name, string Peer, bool HasConnected)
    {
        /// <summary>The id of the client it belongs to. Empty: only the team sees it.</summary>
        public string Client { get; init; } = "";

        /// <summary>What the client calls it. Empty: the same as the team does. Two clients may use the same name, and neither hears of the other.</summary>
        public string Label { get; init; } = "";
    }

    private static string LabelOf(Registration registration) => registration.Label.Length > 0 ? registration.Label : registration.Name;

    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, Member> _members = [];
    private readonly Channel<Member> _added = Channel.CreateUnbounded<Member>();
    private readonly Dictionary<string, Registration> _registrations;

    /// <summary>The group of each server that has one. In a file of its own, because the hub's own server is not registered.</summary>
    private readonly ConcurrentDictionary<string, string> _groups;
    private readonly string _groupsPath;

    public Hub(string path, LocalServer? local, TimeProvider clock)
    {
        (_path, _clock, _groupsPath) = (path, clock, Path.ChangeExtension(path, ".groups.json"));
        _groups = new(OwnFile.Read<Dictionary<string, string>>(_groupsPath) ?? []);
        _registrations = File.Exists(path) ? JsonSerializer.Deserialize<List<Registration>>(File.ReadAllText(path))!.ToDictionary(r => r.Name) : [];
        if (local is not null) _members[Local] = new Member(Local, local);
        foreach (var known in _registrations.Values) AddMember(known.Name, Peer.Parse(known.Peer) ?? throw new InvalidDataException($"{path}: '{known.Peer}' is not the id of a server."));
    }

    /// <summary>
    /// Only on a hub where customers look after their servers themselves: whether a client lets the team look into its servers now. Null on every other hub.
    /// </summary>
    public Func<string, bool>? LetsTeamLook { get; set; }

    public bool IsForCustomers => LetsTeamLook is not null;

    /// <summary>Whether only its client decides about this server. The team may at most look.</summary>
    public bool IsTheirs(string name) => IsForCustomers && ClientOf(name).Length > 0;

    /// <summary>Whether the team may not even look into it now.</summary>
    public bool IsClosed(string name) => LetsTeamLook is { } lets && ClientOf(name) is { Length: > 0 } client && !lets(client);

    /// <summary>The servers that the team looks after, for whatever it is told or may start.</summary>
    public IReadOnlyList<Member> OfTeam => IsForCustomers ? [.. Members.Where(m => !IsTheirs(m.Name))] : Members;

    internal const string OnlyLooks = "On this hub, customers decide about their servers themselves. You can only look.";
    private const string OnlyCustomersAdd = "On this hub, customers add their servers themselves.";

    public IReadOnlyList<Member> Members => _members.Values.OrderBy(m => m.Name != Local).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();

    public Member? Find(string name) => _members.GetValueOrDefault(name);

    /// <summary>All servers but the local one, and from then on each new one.</summary>
    public IAsyncEnumerable<Member> ReadAddedAsync(CancellationToken cancellation) => _added.Reader.ReadAllAsync(cancellation);

    /// <summary>
    /// Hears of every request to another server before it leaves, with the name of the server, and returns what to do with the answer, or null. It sits where the
    /// connection is, so no new way to a server can go around it.
    /// </summary>
    public Func<string, ServerRequest, Func<ServerResponse, Task>?>? Calling { get; set; }

    /// <summary>A server that was set up completely at least once. One that was only added is not missed.</summary>
    public bool HasConnected(string name)
    {
        lock (_lock) return _registrations.GetValueOrDefault(name) is { HasConnected: true };
    }

    /// <returns>Why it cannot be added, or null when it was.</returns>
    public string? Add(string name, string line)
    {
        if (IsForCustomers) return OnlyCustomersAdd;
        if (!IsName(name)) return BadName;
        if (Peer.Parse(line) is not { } peer) return "This is not the line that the server showed. It ends with an id of 64 characters.";
        lock (_lock)
        {
            if (_registrations.ContainsKey(name)) return "There is already a server with this name.";
            if (_members.Values.FirstOrDefault(m => m.Peer?.Id == peer.Id) is { } same) return $"This server is already here, as {same.Name}. If you ran join-hub again to change what the hub may do, that is all.";
            _registrations[name] = new Registration(name, peer.ToString(), false);
            Save();
            AddMember(name, peer);
            return null;
        }
    }

    private const string BadName = "This name cannot be used. Small letters, digits, dots and dashes are fine.";

    internal static bool IsName(string name) => Name().IsMatch(name) && name is not (Local or All);

    /// <returns>Why the client cannot have one more server with this name, or null.</returns>
    public string? WhyNotFor(Client client, string label)
    {
        if (!IsName(label)) return BadName;
        lock (_lock)
        {
            var own = _registrations.Values.Where(r => r.Client == client.Id).ToList();
            if (own.Exists(r => LabelOf(r) == label)) return "You already have a server with this name.";
            return client.MostServers is { } most && own.Count >= most ? $"You may have {most} server{(most == 1 ? "" : "s")} at most, and have {own.Count}. Remove one first, or ask for more." : null;
        }
    }

    /// <summary>A server that somebody of the client adds. Nothing in the answer says anything about the servers of others.</summary>
    /// <param name="label">What the client calls it.</param>
    /// <param name="id">Of its key. It calls this hub, so there is no address.</param>
    /// <returns>Its name for the team, or why it cannot be added.</returns>
    public (string Name, string? Problem) AddFor(Client client, string label, string id)
    {
        if (Peer.Parse(id) is not { HasAddress: false } peer) return ("", "This is not the id of a server.");
        lock (_lock)
        {
            if (_members.Values.FirstOrDefault(m => m.Peer?.Id == peer.Id) is { } same)
                return ("", FindOf(client.Id, LabelOf(same.Name)) == same ? $"This server is here already, as {LabelOf(same.Name)}." : "This server cannot be added. Ask the people who run this page.");
            if (WhyNotFor(client, label) is { } problem) return ("", problem);
            var name = label;
            for (var i = 2; _registrations.ContainsKey(name); i++) name = $"{label[..Math.Min(label.Length, 35)]}.{i}";
            _registrations[name] = new Registration(name, peer.ToString(), false) { Client = client.Id, Label = label };
            Save();
            AddMember(name, peer);
            return (name, null);
        }
    }

    /// <summary>Also ends its connection, at once.</summary>
    public bool Remove(string name)
    {
        lock (_lock)
        {
            if (!_registrations.Remove(name)) return false;
            Save();
            if (_groups.TryRemove(name, out _)) OwnFile.Write(_groupsPath, _groups);
            _members.TryRemove(name, out var member);
            member?.Dispose();
            return true;
        }
    }

    /// <summary>What the servers have in common, such as a customer. Empty when it is in none.</summary>
    public string GroupOf(string name) => _groups.GetValueOrDefault(name, "");

    /// <param name="group">Empty: none.</param>
    /// <returns>False when there is no such server.</returns>
    public bool SetGroup(string name, string group)
    {
        lock (_lock)
        {
            if (!_members.ContainsKey(name)) return false;
            group = Text.OneLine(group, 40).Trim();
            if (group.Length == 0) _groups.TryRemove(name, out _);
            else _groups[name] = group;
            OwnFile.Write(_groupsPath, _groups);
            return true;
        }
    }

    /// <returns>The id of the client that the server belongs to, or empty.</returns>
    public string ClientOf(string name)
    {
        lock (_lock) return _registrations.GetValueOrDefault(name)?.Client ?? "";
    }

    /// <returns>What the client of this server calls it.</returns>
    public string LabelOf(string name)
    {
        lock (_lock) return _registrations.GetValueOrDefault(name) is { } registration ? LabelOf(registration) : name;
    }

    /// <param name="label">What the client calls it, which may not be its name.</param>
    /// <returns>The server, if it belongs to this client. The hub's own server never does.</returns>
    public Member? FindOf(string client, string label)
    {
        // Under one lock, so that a server that takes over the name of another one is not mistaken for it.
        lock (_lock) return client.Length > 0 && _registrations.Values.FirstOrDefault(r => r.Client == client && LabelOf(r) == label) is { } found ? Find(found.Name) : null;
    }

    public IReadOnlyList<Member> MembersOf(string client)
    {
        lock (_lock) return client.Length == 0 ? [] : [.. Members.Where(m => _registrations.GetValueOrDefault(m.Name)?.Client == client)];
    }

    /// <summary>Gives a server to a client, whose people see it from now on.</summary>
    /// <param name="client">Null: none, so only the team sees it.</param>
    /// <returns>False when there is no such server. The hub's own can belong to nobody.</returns>
    /// <exception cref="RejectedException">It belongs to another client, or this one has as many as it may have.</exception>
    public bool SetClient(string name, Client? client)
    {
        lock (_lock)
        {
            if (_registrations.GetValueOrDefault(name) is not { } registration) return false;
            if (registration.Client == (client?.Id ?? "")) return true;
            if (IsForCustomers) throw new RejectedException(OnlyCustomersAdd);
            // In two steps, because a slip here would show the server of one client to another.
            if (registration.Client.Length > 0 && client is not null) throw new RejectedException($"{name} belongs to another client. Take it away there first.");
            // The only way in which a client gets a server. Under the lock, so that two at the same time cannot both be the last one.
            if (client?.MostServers is { } most && _registrations.Values.Count(r => r.Client == client.Id) is var has && has >= most)
                throw new RejectedException($"{client.Name} may have {most} server{(most == 1 ? "" : "s")} at most, and has {has}. {name} was not added. Raise the number, or take another server away first.");
            if (client is not null && FindOf(client.Id, name) is { } other) throw new RejectedException($"{client.Name} has another server that it calls {name}, which is {other.Name} here. Nothing was changed.");
            _registrations[name] = registration with { Client = client?.Id ?? "", Label = "" };
            Save();
            return true;
        }
    }

    public Member? FindById(string id) => _members.Values.FirstOrDefault(m => m.Peer?.Id == id);

    /// <summary>Uses a connection to a server until it ends.</summary>
    public async Task ServeAsync(Member member, Link link, CancellationToken cancellation)
    {
        lock (_lock)
            if (_registrations.GetValueOrDefault(member.Name) is { HasConnected: false } registration)
            {
                _registrations[member.Name] = registration with { HasConnected = true };
                Save();
            }

        member.Problem = "";
        await ((RemoteServer)member.Server).RunAsync(link, cancellation);
    }

    private void AddMember(string name, Peer peer)
    {
        var member = new Member(name, new RemoteServer { Calling = r => Calling?.Invoke(name, r) }, peer) { LastSeen = _clock.GetUtcNow() };
        Put(member);
        _added.Writer.TryWrite(member);
    }

    internal void Put(Member member) => _members[member.Name] = member;

    private void Save() => AtomicFile.Write(_path, JsonSerializer.Serialize(_registrations.Values));

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.-]{0,40}\z")]
    private static partial Regex Name();
}

/// <summary>Calls the servers whose address the hub knows, and with <c>hub.acceptCalls</c> takes the calls of the others.</summary>
public sealed class HubLinks(Hub hub, HubSettings settings, Identity me, ILogger<HubLinks> logger) : BackgroundService, ICallee
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var calling = new List<Task>();
        try
        {
            await foreach (var member in hub.ReadAddedAsync(stoppingToken))
            {
                calling.RemoveAll(t => t.IsCompleted);
                if (member.Peer is { HasAddress: true } peer) calling.Add(CallAsync(member, peer, stoppingToken));
            }
        }
        catch (OperationCanceledException)
        {
            await Task.WhenAll(calling);
        }
    }

    private async Task CallAsync(Member member, Peer peer, CancellationToken stoppingToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, member.Removed);
        await LinkCaller.KeepCallingAsync(peer, me, link => ServeAsync(member, link, either.Token), error =>
        {
            // The same reason again and again is only news once.
            if (member.Problem != error) logger.LogWarning("No connection to {Server} at {Address}: {Error}", member.Name, peer.Address, error);
            member.Problem = error;
        }, either.Token);
    }

    public bool Expects(string id) => settings.AcceptCalls && hub.FindById(id) is not null;

    public async Task AnswerAsync(Link link, CancellationToken cancellation)
    {
        // It may have been removed since the handshake.
        if (hub.FindById(link.PeerId) is { } member) await ServeAsync(member, link, cancellation);
    }

    private async Task ServeAsync(Member member, Link link, CancellationToken cancellation)
    {
        logger.LogInformation("{Server} is connected", member.Name);
        await hub.ServeAsync(member, link, cancellation);
        logger.LogInformation("{Server} is disconnected", member.Name);
    }
}

/// <summary>Tells people something that is not about an incident of this Quibbon.</summary>
public interface IAnnouncer
{
    /// <param name="quiet">Good news, which can wait until somebody looks.</param>
    void Announce(string text, bool quiet = false);
}

/// <summary>Reads how every server is doing, and tells people about servers that are gone or need them.</summary>
public sealed class HubService(Hub hub, HubSettings settings, IEnumerable<IAnnouncer> announcers, Told told, TimeProvider clock, ILogger<HubService> logger) : BackgroundService
{
    private const int MaxReport = 1500;

    /// <summary>So long the servers may have different versions, because they are updated one after the other.</summary>
    private static readonly TimeSpan UpdatePatience = TimeSpan.FromHours(1);

    private readonly DateTimeOffset _started = clock.GetUtcNow();
    private readonly Dictionary<string, DateTimeOffset> _outdated = [];
    private readonly HashSet<string> _missing = [];
    private readonly Dictionary<Member, Task> _reading = [];
    private readonly Dictionary<string, Sent> _sent = [];

    /// <summary>So long a round waits for the servers. Who answers later is part of the next one.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>What the hub passed on of one server in the last hour.</summary>
    private sealed class Sent
    {
        public Queue<DateTimeOffset> Times { get; } = [];
        public bool SaidMore { get; set; }
    }

    /// <summary>The channels hold only so much, and it is for all servers.</summary>
    private const int MostInAnHour = 30;

    /// <summary>What was told of each server, as one text. It is kept, because otherwise every restart of the hub would tell it all again.</summary>
    private static string OpenOf(string server) => $"open:{server}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                await RefreshAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Reading the servers failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RefreshAsync(CancellationToken cancellation)
    {
        var members = hub.Members;
        foreach (var gone in _reading.Keys.Except(members).ToList()) _reading.Remove(gone);
        foreach (var member in members.Where(m => _reading.GetValueOrDefault(m) is not { IsCompleted: false })) _reading[member] = ReadAsync(member, cancellation);
        await Task.WhenAny(Task.WhenAll(_reading.Values), Task.Delay(Patience, cancellation));
        cancellation.ThrowIfCancellationRequested();

        foreach (var member in members.Where(m => m.Name != Hub.Local))
        {
            // Each server by itself: trouble with one is no reason to be silent about the next.
            try
            {
                TellOf(member);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Telling of {Server} failed", member.Name);
            }
        }
    }

    private void TellOf(Member member)
    {
        // Its own people get these messages. The team only hears that a server is behind, because an old one can miss a fix of Quibbon.
        if (hub.IsTheirs(member.Name))
        {
            if (member.Summary is { } theirs) TellOfVersion(member, theirs);
            return;
        }

        if (member.IsOnline)
        {
            if (_missing.Remove(member.Name)) Announce($"🟢 {member.Name} is connected again.");
        }
        else if (hub.HasConnected(member.Name) && clock.GetUtcNow() - member.LastSeen >= TimeSpan.FromMinutes(settings.OfflineMinutes) && _missing.Add(member.Name))
            Announce($"🔴 {member.Name} has not been connected to the hub for {settings.OfflineMinutes:0.#} min. The server or its network may be down.");

        // Also while it is offline, so nothing is told twice when it comes back.
        if (member.Summary is { } any) TellOfVersion(member, any);
        if (member.Summary is not { AlertsItself: false } summary) return;
        TellOfReports(member, summary);
        if (summary.UpdateNotice is { Length: > 0 } notice && told.Tell($"dotnet:{member.Name}", notice)) Pass(member, $"🟠 {member.Name}: {Text.OneLine(notice, 400)}");
        var before = (told.Last(OpenOf(member.Name)) ?? "").Split(' ').ToHashSet();
        var current = new List<string>();
        foreach (var incident in summary.Open.Where(i => i is { IsSilent: false, State: IncidentState.WaitingForApproval or IncidentState.NeedsYou }))
        {
            var mark = $"{incident.Id}:{incident.State}";
            current.Add(mark);
            if (!before.Contains(mark))
                Pass(member, $"🟠 {member.Name}: {Text.OneLine(incident.Title, 200)}\n{(incident.State == IncidentState.WaitingForApproval ? "A fix waits for your approval" : "This needs you")} on {(incident.State == IncidentState.WaitingForApproval && !member.IsManaged ? "its own" : "the hub's")} dashboard.");
        }

        told.Tell(OpenOf(member.Name), string.Join(' ', current.Order(StringComparer.Ordinal)));
    }

    /// <summary>Tells people what a server says. That it is away, or back, is what the hub sees itself, and does not count.</summary>
    private void Pass(Member member, string text, bool quiet = false)
    {
        if (!_sent.TryGetValue(member.Name, out var sent)) _sent[member.Name] = sent = new Sent();
        var now = clock.GetUtcNow();
        while (sent.Times.TryPeek(out var first) && now - first >= TimeSpan.FromHours(1)) sent.Times.Dequeue();
        if (sent.Times.Count < MostInAnHour)
        {
            sent.Times.Enqueue(now);
            sent.SaidMore = false;
            Announce(text, quiet);
        }
        else if (!sent.SaidMore)
        {
            sent.SaidMore = true;
            Announce($"🟠 {member.Name} sends so many messages that you get no more of them for now. Look at it on the dashboard of the hub.");
        }
    }

    /// <summary>Each report once, also those that were written while the hub was away.</summary>
    private void TellOfReports(Member member, ServerSummary summary)
    {
        var subject = $"reports:{member.Name}";
        var last = DateTimeOffset.TryParse(told.Last(subject), CultureInfo.InvariantCulture, out var known) ? known : _started;
        foreach (var report in (summary.Reports ?? []).Where(r => r is { Name: not null, Text: not null } && r.At > last).OrderBy(r => r.At).Take(5))
        {
            told.Tell(subject, report.At.ToString("O", CultureInfo.InvariantCulture));
            Pass(member, $"{(report.IsFine ? "🟢" : "🟠")} {member.Name}: {Text.OneLine(report.Name, 100)}\n{Text.Truncate(Text.Clean(report.Text), MaxReport)}", quiet: report.IsFine);
        }
    }

    private void TellOfVersion(Member member, ServerSummary summary)
    {
        if (!Version.TryParse(summary.Version, out var its) || its >= Version.Parse(LocalServer.Version))
        {
            _outdated.Remove(member.Name);
            return;
        }

        _outdated.TryAdd(member.Name, clock.GetUtcNow());
        if (clock.GetUtcNow() - _outdated[member.Name] >= UpdatePatience && told.Tell($"version:{member.Name}", $"{its} {LocalServer.Version}"))
            Pass(member, $"🟠 {member.Name} still runs Quibbon {its}, and the hub has {LocalServer.Version}. Update it, so that it gets the same fixes.");
    }

    private async Task ReadAsync(Member member, CancellationToken cancellation)
    {
        if (member.Server is RemoteServer { IsConnected: false }) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var response = await member.Server.CallAsync(new ServerRequest(ServerOperation.Summary), limit.Token);
            if (!response.IsOk) return;
            if (response.Json is { Length: > ServerSummary.LongestJson }) throw new JsonException("It is too long.");
            if (response.Read<ServerSummary>().Checked() is { } summary) (member.Summary, member.LastSeen) = (summary, clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            // One slow server must not hold up the others.
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("{Server} sent an answer this hub does not understand. Do both run the same version of Quibbon? {Error}", member.Name, e.Message);
        }
    }

    private void Announce(string text, bool quiet = false)
    {
        foreach (var announcer in announcers) announcer.Announce(text, quiet);
    }
}
