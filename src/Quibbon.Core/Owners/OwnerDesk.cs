using System.Security.Cryptography;
using System.Text.Json;
using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Owners;

/// <summary>Finds out whether an owner of this server wants something, in this process or behind the helper.</summary>
public interface IOwners
{
    /// <summary>A number for one <see cref="Statement"/>.</summary>
    Task<string> AskAsync(CancellationToken cancellation);

    /// <returns>The name of the owner who signed it.</returns>
    /// <exception cref="RejectedException">No owner signed exactly this, and just now.</exception>
    Task<string> CheckAsync(Statement statement, OwnerSignature signature, CancellationToken cancellation);

    Task<PeopleNow> PeopleAsync(CancellationToken cancellation);

    /// <summary>From now on, only the passkeys in this list count.</summary>
    /// <returns>The number of the list that counts now.</returns>
    /// <exception cref="RejectedException">No owner of this server signed it, or it is older than the one that counts.</exception>
    Task<int> ChangePeopleAsync(SignedPeople people, CancellationToken cancellation);
}

/// <summary>
/// The side with the rights. The owners are in a file that only root can change, and this has its own copy of it, so neither the hub nor the service that
/// talks to the hub can add one. What an owner signed goes into the audit log in full.
/// Later lists of people are signed by an owner, and are kept where only this side can write.
/// </summary>
public sealed class OwnerDesk : IOwners
{
    /// <param name="Begin">Of the command that joined the hub. After another one, this list does not count any more: that is the way back for whoever lost every passkey.</param>
    private sealed record Kept(string Begin, PeopleList List);

    private readonly OwnerCheck _check;
    private readonly AuditLog _audit;
    private readonly string _path, _begin;
    private readonly int _first;
    private readonly bool _isUsed;

    /// <summary>The last list from before the command was run again. An older one of the same client does not count any more, whatever number the command has.</summary>
    private readonly PeopleList? _before;
    private readonly Lock _lock = new();
    private PeopleNow _now;
    private string _team = "";

    /// <param name="path">Where the signed list is kept. Only the side with the rights may write there.</param>
    public OwnerDesk(Settings settings, AuditLog audit, TimeProvider clock, string path)
    {
        var (fleet, page) = (settings.Fleet, new Uri(settings.Fleet.ApprovalPage));
        (_path, _audit, _first, _isUsed) = (path, audit, fleet.FirstList, fleet.NeedsOwner);
        _begin = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { fleet.Hub, fleet.Owners, fleet.Approvers, fleet.ApprovalPage, fleet.FirstList })));
        _now = new PeopleNow(0, OwnerKey.AllOf(fleet));
        if (_isUsed && OwnFile.Read<Kept>(path) is { List: { } list } kept)
        {
            if (kept.Begin == _begin && list.Read() is { } keys) (_now, _team) = (new PeopleNow(list.Version, keys), list.Team);
            else _before = list;
        }

        _check = new OwnerCheck(page, DomainOf(page), () => Now.Keys, clock);
    }

    private PeopleNow Now
    {
        get
        {
            lock (_lock) return _now;
        }
    }

    public Task<PeopleNow> PeopleAsync(CancellationToken cancellation) => Task.FromResult(Now);

    public Task<int> ChangePeopleAsync(SignedPeople people, CancellationToken cancellation)
    {
        if (!_isUsed) throw new RejectedException("This server has no owners (fleet.access).");
        if (people is not { List: { } list, Signatures: { } signatures } || signatures.Any(s => s is not { Number: not null, Answer: not null }) || list.Read() is not { } keys) throw new RejectedException("The list of people cannot be read.");
        lock (_lock)
        {
            // The same list again, after an answer that got lost.
            if (list.Version <= _now.Version || list.Version < _first || (list.Team == _before?.Team && list.Version < _before.Version)) throw new RejectedException($"This server has a newer list of people than number {list.Version}.");
            if (list.Version - Math.Max(_now.Version, Math.Max(_first, _before?.Version ?? 0)) > PeopleList.MostAhead) throw new RejectedException("The number of this list is far too high.");
            if (_team.Length > 0 && list.Team != _team) throw new RejectedException("This list of people is for the servers of somebody else.");
            var answer = _check.Check(people, _now.Keys);
            if (answer.Owner is not { } owner) throw new RejectedException(answer.Problem);
            // First the file: after a restart, nobody who was removed may be back.
            OwnFile.Write(_path, new Kept(_begin, list), toDisk: true, onlyOwner: true);
            (_now, _team) = (new PeopleNow(list.Version, keys), list.Team);
            _audit.Write("people_changed", new { owner = owner.Name, key = owner.Id, list.Version, list.Text });
            return Task.FromResult(list.Version);
        }
    }

    public Task<string> AskAsync(CancellationToken cancellation) => Task.FromResult(_check.Ask());

    public Task<string> CheckAsync(Statement statement, OwnerSignature signature, CancellationToken cancellation)
    {
        var answer = _check.Check(statement, signature);
        if (answer.Owner is not { } owner) throw new RejectedException(answer.Problem);
        _audit.Write("owner_signed", new { owner = owner.Name, key = owner.Id, statement.Machine, statement.Subject, statement.Choice, statement.Text });
        return Task.FromResult(owner.Name);
    }

    /// <summary>The passkeys are made for the domain above the page, so that the same one can also sign in to the hub.</summary>
    public static string DomainOf(Uri page) => page.HostNameType == UriHostNameType.Dns && page.IdnHost.Split('.') is { Length: > 2 } parts ? string.Join('.', parts[1..]) : page.IdnHost;
}
