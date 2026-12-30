using System.Collections.Concurrent;
using System.Text.Json;
using Quibbon.Actions;
using Quibbon.Alerts;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Phones;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>
/// Tells the people of clients about their own servers. This is the only place that decides who of them hears what. It looks at the servers itself and
/// takes no text from the alerts of the team, which are about the whole hub. Whose a server is, who belongs to the client and what they chose is asked
/// again right before each message leaves, also when it waited or is tried again.
/// </summary>
public sealed class ClientAlerts(Settings settings, Hub hub, ClientBook clients, AccountBook book, WebPush push, string path, TimeProvider clock, ILogger<ClientAlerts> logger) : BackgroundService
{
    /// <summary>For one person in an hour, by e-mail and in the same way on the devices. After that, one more message says that there is more.</summary>
    internal const int MostInAnHour = 20;

    /// <summary>A server tells no more open incidents than this, so one that is missing in a full list may still be there.</summary>
    private const int FullList = 50;
    private const int MostWaiting = 50, MostTests = 3, MostAtOnce = 4, LongestId = 64;

    /// <summary>A server that comes and goes is offline only once in this time.</summary>
    private static readonly TimeSpan BetweenOutages = TimeSpan.FromMinutes(30), Hour = TimeSpan.FromHours(1), TestTime = TimeSpan.FromMinutes(10), Patience = TimeSpan.FromSeconds(10);

    private const string ByMail = "mail", ByPush = "push";

    private enum Absence { None, Told, FromBefore }

    /// <param name="IsTold">Not when it was open before the server came to the client, or is silent.</param>
    private sealed record Known(string Title, IReadOnlyList<IncidentState> States, bool IsTold);

    /// <summary>What a client was told of a server. It is kept, because otherwise every restart would tell it again.</summary>
    /// <param name="Open">Null until the server was heard for the first time.</param>
    private sealed record Seen(string Client, string Server, string Peer, Absence Absence, DateTimeOffset? OfflineAt, Dictionary<string, Known>? Open);

    /// <summary>What waits for one person on one way, so that a mailbox that does not answer holds up nothing else.</summary>
    private sealed class Line
    {
        public Queue<ClientMessage> Waiting { get; } = [];
        public bool IsRunning { get; set; }
    }

    private sealed class Count
    {
        public Queue<DateTimeOffset> Times { get; } = [];
        public bool SaidMore { get; set; }
    }

    private readonly Uri _url = new(settings.ClientAccess.Url);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Account, string Way), Line> _lines = [];
    private readonly Dictionary<string, Count> _counts = [], _tests = [];
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = [];
    private readonly ConcurrentDictionary<string, string> _problems = [];
    private List<Seen> _seen = OwnFile.Read<List<Seen>>(path) ?? [];
    private string _written = "";
    private int _running;

    /// <summary>Between the tries for one message.</summary>
    internal IReadOnlyList<TimeSpan> Waits { get; init; } = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    public bool HasMail => settings.Email.Enabled;

    public string PushKey => push.PublicKey;

    /// <summary>Why the last mail to somebody was not delivered, for the administrator. Empty: it was, or there was none.</summary>
    public string ProblemOf(string account) => _problems.GetValueOrDefault(account, "");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                Look();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Looking for news for the clients failed");
            }
        }
    }

    /// <summary>Compares each server of a client with what the client knows.</summary>
    internal void Look()
    {
        var news = new List<ClientMessage>();
        // A server that is not with the client any more is forgotten here. If it comes back, it begins anew.
        var next = (from client in clients.All from member in hub.MembersOf(client.Id) select Compare(client.Id, member, news)).ToList();
        var text = JsonSerializer.Serialize(next);
        _seen = next;
        if (text != _written)
        {
            // Before anything is sent. After a crash, one message less is better than each of them twice.
            OwnFile.Write(path, next);
            _written = text;
        }

        foreach (var message in news) Tell(message);
    }

    private Seen Compare(string client, Member member, List<ClientMessage> news)
    {
        var (now, peer, label) = (clock.GetUtcNow(), member.Peer?.Id ?? "", hub.LabelOf(member.Name));
        void Add(ClientNews what, DateTimeOffset at, string title = "", string incident = "") => news.Add(new ClientMessage(what, client, label, peer, title, incident, at));
        // The hub may replace it at any time.
        var summary = member.Summary;
        var open = summary?.Open.Where(i => i is { Id: { Length: > 0 and <= LongestId }, Title: not null }).DistinctBy(i => i.Id).ToList();
        var isMissing = !member.IsOnline && hub.HasConnected(member.Name);

        if (_seen.Find(s => s.Client == client && s.Server == label && s.Peer == peer) is not { } seen)
            return new Seen(client, label, peer, isMissing ? Absence.FromBefore : Absence.None, null, open is null ? null : FromBefore(open));

        if (member.IsOnline && seen.Absence != Absence.None)
        {
            if (seen.Absence == Absence.Told) Add(ClientNews.Back, now);
            seen = seen with { Absence = Absence.None };
        }
        else if (isMissing && seen.Absence == Absence.None && now - member.LastSeen >= TimeSpan.FromMinutes(settings.Hub.OfflineMinutes) && !(now - seen.OfflineAt < BetweenOutages))
        {
            Add(ClientNews.Offline, member.LastSeen);
            seen = seen with { Absence = Absence.Told, OfflineAt = now };
        }

        if (open is null) return seen;
        if (seen.Open is null) return seen with { Open = FromBefore(open) };
        var known = new Dictionary<string, Known>();
        foreach (var incident in open)
        {
            var before = seen.Open.GetValueOrDefault(incident.Id);
            if (incident.IsSilent)
            {
                if (before is not null) known[incident.Id] = before with { IsTold = false };
            }
            else if (!Waits(incident) || before is { IsTold: false } || before?.States.Contains(incident.State) == true)
            {
                if (before is not null) known[incident.Id] = before;
            }
            else
            {
                known[incident.Id] = new Known(Text.OneLine(incident.Title, 200), [.. before?.States ?? [], incident.State], true);
                Add(incident.State == IncidentState.WaitingForApproval ? ClientNews.WaitsForApproval : ClientNews.NeedsPerson, now, incident.Title, incident.Id);
            }
        }

        foreach (var (id, gone) in seen.Open.Where(o => open.All(i => i.Id != o.Key)))
        {
            if (summary!.Open.Count >= FullList) known[id] = gone;
            else if (gone.IsTold) Add(ClientNews.Closed, now, gone.Title, id);
        }

        return seen with { Open = known };

        // Also what Quibbon still works on or keeps silent, because it began before.
        static Dictionary<string, Known> FromBefore(IEnumerable<OpenIncident> open) => open.ToDictionary(i => i.Id, i => new Known(Text.OneLine(i.Title, 200), [i.State], false));
        static bool Waits(OpenIncident incident) => incident is { IsSilent: false, State: IncidentState.WaitingForApproval or IncidentState.NeedsYou };
    }

    /// <summary>The ways on which somebody wants alerts now.</summary>
    private IEnumerable<string> WaysOf(Account account)
    {
        if (HasMail && account is { MailOn: true, Email.Length: > 0 }) yield return ByMail;
        if (account.Passkeys.Any(p => p.Devices.Count > 0)) yield return ByPush;
    }

    /// <summary>To everybody of the client of this message who wants alerts.</summary>
    internal void Tell(ClientMessage message)
    {
        foreach (var account in book.All.Where(a => a.Client == message.Client))
        {
            lock (_lock)
                foreach (var way in WaysOf(account)) Queue(account.Id, way, message);
        }
    }

    private Count CountOf(Dictionary<string, Count> counts, string whose, TimeSpan time)
    {
        if (!counts.TryGetValue(whose, out var count)) counts[whose] = count = new Count();
        while (count.Times.TryPeek(out var first) && clock.GetUtcNow() - first >= time) count.Times.Dequeue();
        return count;
    }

    private void Queue(string account, string way, ClientMessage message)
    {
        if (!_lines.TryGetValue((account, way), out var line)) _lines[(account, way)] = line = new Line();
        if (line.Waiting.Count >= MostWaiting) line.Waiting.Dequeue();
        line.Waiting.Enqueue(message);
        if (line.IsRunning || _stop.IsCancellationRequested) return;
        line.IsRunning = true;
        Interlocked.Increment(ref _running);
        _ = Task.Run(() => WorkAsync(account, way, line));
    }

    private async Task WorkAsync(string account, string way, Line line)
    {
        try
        {
            while (true)
            {
                ClientMessage? message;
                Count count;
                bool isMore;
                lock (_lock)
                {
                    if (!line.Waiting.TryDequeue(out message))
                    {
                        line.IsRunning = false;
                        _lines.Remove((account, way));
                        return;
                    }

                    // Counted when it is sent, so that what waited for a mail server does not arrive all at once.
                    count = CountOf(_counts, $"{account} {way}", Hour);
                    isMore = count.Times.Count >= MostInAnHour;
                    if (isMore && count.SaidMore) continue;
                    if (!isMore) count.SaidMore = false;
                }

                if (isMore) message = new ClientMessage(ClientNews.More, message.Client, "", "", "", "", clock.GetUtcNow());
                try
                {
                    if (!await DeliverAsync(account, way, message, _stop.Token)) continue;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "An alert for somebody of a client was not sent");
                    continue;
                }

                lock (_lock)
                    if (isMore) count.SaidMore = true;
                    else count.Times.Enqueue(clock.GetUtcNow());
            }
        }
        catch (OperationCanceledException)
        {
            // Quibbon stops.
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    /// <returns>Whether it was sent. Not when it is for nobody any more.</returns>
    private async Task<bool> DeliverAsync(string id, string way, ClientMessage message, CancellationToken cancellation)
    {
        var reached = new HashSet<string>();
        for (var attempt = 0; ; attempt++)
        {
            var gate = _gates.GetOrAdd(message.Client, _ => new SemaphoreSlim(MostAtOnce));
            await gate.WaitAsync(cancellation);
            try
            {
                // Asked for each try, because meanwhile somebody may have decided, or the right may be gone. Who receives it is looked up after that.
                message = message with { IsForThem = await IsForAsync(id, message, cancellation) };
                if (Receiver(id, message) is not { } account) return false;
                if (!account.MayApprove) message = message with { IsForThem = false };
                return way == ByMail ? await MailAsync(account, message, cancellation) : await PushAsync(id, message, reached, cancellation);
            }
            catch (IOException e)
            {
                logger.LogWarning("An alert for the account {Id} of a client was not sent by {Way} (attempt {Attempt}): {Error}", id, way, attempt + 1, e.Message);
                if (attempt == Waits.Count) return false;
            }
            finally
            {
                gate.Release();
            }

            await Task.Delay(Waits[attempt], cancellation);
        }
    }

    /// <summary>Whether a fix waits that this person may approve. When the server does not say, nobody is asked for anything.</summary>
    private async Task<bool> IsForAsync(string id, ClientMessage message, CancellationToken cancellation)
    {
        if (message.News != ClientNews.WaitsForApproval || Receiver(id, message) is not { MayApprove: true } account || hub.FindOf(account.Client, message.Server) is not { } member || !(member.IsManaged || member.NeedsOwner)) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Patience);
        try
        {
            var response = await member.Server.CallAsync(new ServerRequest(ServerOperation.Incident, message.Incident), limit.Token);
            return response.Status == StatusCodes.Status200OK && response.Read<Incident>().Proposals.Any(p => p.State == ProposalState.Pending && (member.NeedsOwner ? p.Action != AnyCommandAction.ActionName : ClientFixes.EffectOf(p) is not null));
        }
        catch (Exception e) when (e is JsonException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The border between the clients. Whoever changes it changes who learns of which server.</summary>
    /// <returns>The person as they are now, if this message is for them now.</returns>
    private Account? Receiver(string id, ClientMessage message) =>
        book.Find(id) is { Client.Length: > 0 } account && account.Client == message.Client && clients.HasAccess(account.Client)
        && (message.Server.Length == 0 || hub.FindOf(account.Client, message.Server)?.Peer?.Id == message.Peer) ? account : null;

    private async Task<bool> MailAsync(Account account, ClientMessage message, CancellationToken cancellation)
    {
        if (!HasMail || account is not { MailOn: true, Email.Length: > 0 }) return false;
        using var mail = ClientWords.Mail(message, _url, settings.Email.From, account.Email);
        try
        {
            await MailPost.SendAsync(settings.Email, mail, cancellation, _url.IdnHost);
            _problems.TryRemove(account.Id, out _);
            return true;
        }
        catch (IOException e)
        {
            _problems[account.Id] = Text.OneLine(e.Message, 300);
            throw;
        }
    }

    /// <param name="reached">The devices that have it already. A second try is only for the others.</param>
    private async Task<bool> PushAsync(string id, ClientMessage message, HashSet<string> reached, CancellationToken cancellation)
    {
        var words = ClientWords.Push(message, _url);
        var text = JsonSerializer.Serialize(words, IncidentStore.Json);
        IOException? failed = null;
        foreach (var address in DevicesOf(Receiver(id, message)))
        {
            // Each one takes time, in which anything may have changed.
            if (reached.Contains(address.Endpoint) || !DevicesOf(Receiver(id, message)).Contains(address)) continue;
            try
            {
                if (!WebPush.IsValid(address) || !await push.SendAsync(address, text, message.News is not (ClientNews.Back or ClientNews.Closed), cancellation)) book.RemoveDevice(id, address.Endpoint);
                reached.Add(address.Endpoint);
            }
            catch (IOException e)
            {
                failed = e;
            }
        }

        return failed is null ? reached.Count > 0 : throw failed;
    }

    private static List<PushAddress> DevicesOf(Account? account) => [.. (account?.Passkeys ?? []).SelectMany(p => p.Devices).Select(d => d.Address)];

    /// <summary>Sends somebody of a client the link that an administrator made for them, once and at once.</summary>
    /// <exception cref="IOException">It was not delivered. The message does not hold the code.</exception>
    public async Task InviteAsync(Account account, string code, bool isNew, CancellationToken cancellation)
    {
        using var mail = ClientWords.Invitation(account.Name, code, account.CodeUntil, isNew, _url, settings.Email.From, account.Email);
        try
        {
            await MailPost.SendAsync(settings.Email, mail, cancellation, _url.IdnHost);
        }
        catch (IOException e)
        {
            throw new IOException(Text.OneLine(e.Message, 300).Replace(code, "(the code)", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Sends a test to the person who asked for it, and to nobody else.</summary>
    /// <returns>What did not work, or null.</returns>
    /// <exception cref="RejectedException">There is nowhere to send it, or it was too often.</exception>
    public async Task<string?> TestAsync(string id, CancellationToken cancellation)
    {
        if (book.Find(id) is { Client.Length: > 0 } ended && !clients.HasAccess(ended.Client)) throw new RejectedException("Your access has ended, so there are no alerts.");
        if (book.Find(id) is not { Client.Length: > 0 } account || WaysOf(account).ToList() is not { Count: > 0 } ways) throw new RejectedException("Your alerts are off.");
        lock (_lock)
        {
            var count = CountOf(_tests, id, TestTime);
            if (count.Times.Count >= MostTests) throw new RejectedException("You sent some tests already. Wait ten minutes.");
            count.Times.Enqueue(clock.GetUtcNow());
        }

        var failed = new List<string>();
        var message = new ClientMessage(ClientNews.Test, account.Client, "", "", "", "", clock.GetUtcNow());
        foreach (var way in ways)
        {
            try
            {
                if (way == ByMail) await MailAsync(account, message, cancellation);
                else await PushAsync(id, message, [], cancellation);
            }
            catch (IOException e)
            {
                logger.LogWarning("A test for {Name} of a client was not sent by {Way}: {Error}", account.Name, way, e.Message);
                failed.Add(way == ByMail ? "The e-mail was not sent. The people who run this page can see why." : "The notification did not reach every device. Try again later.");
            }
        }

        return failed.Count == 0 ? null : string.Join(' ', failed);
    }

    /// <summary>For tests: until nothing is on its way.</summary>
    internal async Task WhenSentAsync()
    {
        while (Volatile.Read(ref _running) > 0) await Task.Delay(5);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync();
        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _stop.Cancel();
        base.Dispose();
    }
}
