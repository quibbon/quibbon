using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using Quibbon.Entrances;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Owners;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>
/// The lists of the people whose passkey counts on the servers of each client, as the owners signed them. The hub keeps them for servers that are away, and
/// cannot make one itself. What it checks here only spares the servers a list that they would refuse.
/// </summary>
/// <param name="page">The approval page.</param>
public sealed class PeopleBook(string path, AccountBook book, Uri page, TimeProvider clock)
{
    /// <summary>Enough for years, and a server can always be joined again.</summary>
    private const int MostLists = 500, MostSignatures = 20, MostMissing = 1000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, List<SignedPeople>> _lists = OwnFile.Read<Dictionary<string, List<SignedPeople>>>(path) ?? [];
    private readonly Dictionary<string, int> _seen = [];
    private readonly OwnerCheck _check = new(page, OwnerDesk.DomainOf(page), () => [], clock);

    public static string FileIn(string data) => Path.Combine(data, "client-people.json");

    internal int HighestOf(string client)
    {
        lock (_lock) return Math.Max(Latest(client)?.List.Version ?? 0, _seen.GetValueOrDefault(client));
    }

    public SignedPeople? Latest(string client)
    {
        lock (_lock) return _lists.GetValueOrDefault(client)?.LastOrDefault();
    }

    /// <summary>In the order in which they were signed. A server that was away for long may need one after the other, because each is signed by somebody in the one before.</summary>
    public IReadOnlyList<SignedPeople> After(string client, int version)
    {
        lock (_lock) return [.. (_lists.GetValueOrDefault(client) ?? []).Where(l => l.List.Version > version)];
    }

    /// <summary>A server has this list. When the hub is back from an old backup, the next one still gets a higher number. A server that says something impossible is not believed, because the other servers would refuse a number that is far too high.</summary>
    public void Saw(string client, int version)
    {
        lock (_lock)
            if (version <= (Latest(client)?.List.Version ?? 0) + MostMissing && version > _seen.GetValueOrDefault(client)) _seen[client] = version;
    }

    /// <summary>The list as the accounts are now, for an owner to sign.</summary>
    /// <returns>It has the number of the last one when nothing changed since. Null while no owner has a passkey.</returns>
    public PeopleList? ToSign(string client)
    {
        var keys = book.Of(client).Where(a => a.MayApprove).SelectMany(LinesOf).ToList();
        if (keys.All(k => k.OnlyApproves)) return null;
        lock (_lock)
        {
            var (text, last) = (PeopleList.Write(keys), Latest(client)?.List);
            var highest = Math.Max(last?.Version ?? 0, _seen.GetValueOrDefault(client));
            return last is not null && last.Text == text && last.Version == highest ? last : new PeopleList(client, highest + 1, text);
        }
    }

    /// <summary>What each passkey of somebody is on a list.</summary>
    internal static IEnumerable<OwnerKey> LinesOf(Account account) => account.Passkeys
        .Select(p => PasskeyKey.ToLine(p.Key.PublicKey) is { } key ? new OwnerKey(account.Name, Base64Url.EncodeToString(p.Key.Id), key) { OnlyApproves = !account.IsOwner } : null).OfType<OwnerKey>();

    /// <summary>Keeps what an owner signed.</summary>
    /// <param name="me">The one who is signed in. Only a passkey of theirs is good here.</param>
    /// <exception cref="RejectedException">It is not the list of now, or not signed by this owner.</exception>
    public PeopleList Sign(Account me, int version, PeopleSignature signature)
    {
        lock (_lock)
        {
            if (ToSign(me.Client) is not { } list || list.Version != version) throw new RejectedException("The people changed meanwhile, so this signature is for an old list. Sign the new one.");
            var mine = LinesOf(me).ToList();
            if (_check.Check(new SignedPeople(list, [signature]), mine) is { Owner: null } answer) throw new RejectedException($"This signature does not count. {answer.Problem}");
            var all = _lists.TryGetValue(me.Client, out var known) ? known : _lists[me.Client] = [];
            if (all.LastOrDefault() is { } last && last.List == list)
                all[^1] = last with { Signatures = [.. last.Signatures.Where(s => s.Answer.Id != signature.Answer.Id).TakeLast(MostSignatures - 1), signature] };
            else all.Add(new SignedPeople(list, [signature]));
            if (all.Count > MostLists) all.RemoveAt(0);
            Save();
            return list;
        }
    }

    /// <summary>With the client itself.</summary>
    public void Forget(string client)
    {
        lock (_lock)
        {
            _seen.Remove(client);
            if (_lists.Remove(client)) Save();
        }
    }

    private void Save() => OwnFile.Write(path, _lists);
}

/// <summary>Brings the signed lists to the servers, as soon as each of them is there. A server only takes one that somebody signed whom it knows.</summary>
public sealed class PeopleCare(Hub hub, PeopleBook book, TimeProvider clock, ILogger<PeopleCare> logger) : BackgroundService
{
    private static readonly TimeSpan Between = TimeSpan.FromSeconds(3), Again = TimeSpan.FromMinutes(10), Patience = TimeSpan.FromSeconds(20);

    /// <param name="For">The last list of the client when the server was asked, with everybody who signed it.</param>
    private sealed record Known(int Version, SignedPeople? For, DateTimeOffset At);

    private readonly ConcurrentDictionary<string, Known> _known = [];

    /// <returns>The number of the list that counts on the server. Null: it was not asked yet.</returns>
    public int? VersionOn(Member member) => member.Peer is { } peer && _known.TryGetValue(peer.Id, out var known) ? known.Version : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Between);
        while (await timer.WaitForNextTickAsync(stoppingToken)) await PassOnAsync(stoppingToken);
    }

    internal Task PassOnAsync(CancellationToken cancellation)
    {
        var members = hub.Members.Where(m => m.Peer is not null).ToList();
        foreach (var gone in _known.Keys.Except(members.Select(m => m.Peer!.Id)).ToList()) _known.TryRemove(gone, out _);
        return Parallel.ForEachAsync(members, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellation }, async (member, token) =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(Patience);
            try
            {
                await PassOnAsync(member, limit.Token);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // One server must not hold up the others. It is asked again.
                logger.LogWarning("The list of people did not get to {Server}: {Error}", member.Name, e.Message);
            }
        });
    }

    private async Task PassOnAsync(Member member, CancellationToken cancellation)
    {
        var (id, client) = (member.Peer!.Id, hub.ClientOf(member.Name));
        if (client.Length == 0 || !member.NeedsOwner || !member.IsOnline)
        {
            // Whoever comes back may have been joined again, and then knows other people.
            _known.TryRemove(id, out _);
            return;
        }

        var latest = book.Latest(client);
        if (_known.TryGetValue(id, out var known) && ReferenceEquals(known.For, latest) && clock.GetUtcNow() - known.At < Again) return;
        var asked = await member.Server.CallAsync(new ServerRequest(ServerOperation.People), cancellation);
        if (!asked.IsOk) return;
        var version = asked.Read<PeopleAnswer>().Version;
        book.Saw(client, version);
        // Usually the last one is enough. Only a server that was away for long, and knows nobody who signed it, needs those between.
        if (latest is not null && version < latest.List.Version && !await GiveAsync(latest))
            foreach (var next in book.After(client, version)) await GiveAsync(next);
        _known[id] = new Known(version, latest, clock.GetUtcNow());

        async Task<bool> GiveAsync(SignedPeople people)
        {
            var response = await member.Server.CallAsync(new ServerRequest(ServerOperation.People) { Text = JsonSerializer.Serialize(people, IncidentStore.Json) }, cancellation);
            if (!response.IsOk) return false;
            version = response.Read<PeopleAnswer>().Version;
            return true;
        }
    }
}

/// <summary>
/// The codes with which a server adds itself to the servers of a client. Each is in one command, and good for one server and one hour. A code gives nobody power over
/// anything: whoever finds one can add a server of their own there, which an owner sees and removes. They are only in memory, so a restart ends them.
/// </summary>
public sealed class ServerCodes(TimeProvider clock)
{
    public static readonly TimeSpan Lasts = TimeSpan.FromHours(1);
    private const int MostOfOne = 10;

    /// <param name="Id">Names it on the page. It opens nothing.</param>
    /// <param name="IsAgain">The server is there already, and the command was run once more, for example with a new passkey.</param>
    public sealed record Open(string Id, string Client, string Label, string By, bool IsAgain, DateTimeOffset Until)
    {
        /// <summary>The id of the server that used it, or empty.</summary>
        public string Server { get; init; } = "";
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Open> _open = [];

    public (Open Kept, string Code) Make(string client, string label, string by, bool isAgain)
    {
        lock (_lock)
        {
            Clean();
            foreach (var old in _open.Where(o => o.Value.Client == client).OrderByDescending(o => o.Value.Until).Skip(MostOfOne - 1).Select(o => o.Key).ToList()) _open.Remove(old);
            var (id, code) = (NewSecret(), NewSecret());
            return (_open[code] = new Open(id, client, label, by, isAgain, clock.GetUtcNow() + Lasts), code);
        }

        static string NewSecret() => System.Security.Cryptography.RandomNumberGenerator.GetHexString(32, lowercase: true);
    }

    /// <param name="add">Adds the server, and returns why that is not possible, or null.</param>
    /// <returns>Null when the code is not good, or was used by another server. The same server may ask again, when it did not hear the answer.</returns>
    public (Open Kept, string? Problem, bool IsNew)? Use(string code, string server, Func<Open, string?> add)
    {
        lock (_lock)
        {
            Clean();
            if (!_open.TryGetValue(code, out var kept) || (kept.Server.Length > 0 && kept.Server != server)) return null;
            if (kept.Server.Length > 0) return (kept, null, false);
            if (add(kept) is { } problem) return (kept, problem, false);
            return (_open[code] = kept with { Server = server }, null, true);
        }
    }

    public Open? Find(string client, string id)
    {
        lock (_lock)
        {
            Clean();
            return _open.Values.FirstOrDefault(o => o.Id == id && o.Client == client);
        }
    }

    private void Clean()
    {
        foreach (var old in _open.Where(o => o.Value.Until <= clock.GetUtcNow()).Select(o => o.Key).ToList()) _open.Remove(old);
    }
}
