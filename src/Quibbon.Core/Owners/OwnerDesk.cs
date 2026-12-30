using Quibbon.Incidents;

namespace Quibbon.Owners;

/// <summary>Finds out whether an owner of this server wants something, in this process or behind the helper.</summary>
public interface IOwners
{
    /// <summary>A number for one <see cref="Statement"/>.</summary>
    Task<string> AskAsync(CancellationToken cancellation);

    /// <returns>The name of the owner who signed it.</returns>
    /// <exception cref="RejectedException">No owner signed exactly this, and just now.</exception>
    Task<string> CheckAsync(Statement statement, OwnerSignature signature, CancellationToken cancellation);
}

/// <summary>
/// The side with the rights. The owners are in a file that only root can change, and this has its own copy of it, so neither the hub nor the service that
/// talks to the hub can add one. What an owner signed goes into the audit log in full.
/// </summary>
public sealed class OwnerDesk : IOwners
{
    private readonly OwnerCheck _check;
    private readonly AuditLog _audit;

    public OwnerDesk(Settings settings, AuditLog audit, TimeProvider clock)
    {
        var owners = settings.Fleet.NeedsOwner ? settings.Fleet.Owners.Select(OwnerKey.Parse).OfType<OwnerKey>().ToList() : [];
        var page = new Uri(settings.Fleet.ApprovalPage);
        (_check, _audit) = (new OwnerCheck(page, DomainOf(page), () => owners, clock), audit);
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
    internal static string DomainOf(Uri page) => page.HostNameType == UriHostNameType.Dns && page.IdnHost.Split('.') is { Length: > 2 } parts ? string.Join('.', parts[1..]) : page.IdnHost;
}
