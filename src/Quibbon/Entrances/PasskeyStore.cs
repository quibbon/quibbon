using Microsoft.AspNetCore.Identity;

namespace Quibbon.Entrances;

/// <summary>A passkey as it is kept in a file. It has only the public key, so whoever reads it cannot sign in.</summary>
public sealed record KeptPasskey(byte[] Id, byte[] PublicKey, DateTimeOffset At, uint Count, string[] Transports, bool IsVerified, bool CanBeCopied, bool IsCopied)
{
    public static KeptPasskey From(UserPasskeyInfo key) => new(key.CredentialId, key.PublicKey, key.CreatedAt, key.SignCount, key.Transports ?? [], key.IsUserVerified, key.IsBackupEligible, key.IsBackedUp);

    public UserPasskeyInfo ToInfo() => new(Id, PublicKey, At, Count, Transports, IsVerified, CanBeCopied, IsCopied, [], []);

    public bool Has(byte[] id) => Id.AsSpan().SequenceEqual(id);
}

/// <summary>What .NET asks for while it checks a passkey. Who has one is only changed by Quibbon itself, never from in there.</summary>
public abstract class PasskeyStore<TUser> : IUserPasskeyStore<TUser> where TUser : class
{
    protected abstract string IdOf(TUser user);
    protected abstract string NameOf(TUser user);

    /// <returns>Null also for somebody who may not sign in here.</returns>
    protected abstract TUser? FindWithPasskey(string id);

    protected abstract TUser? FindByPasskey(byte[] key);
    protected abstract IReadOnlyList<KeptPasskey> PasskeysOf(TUser user);

    Task<IList<UserPasskeyInfo>> IUserPasskeyStore<TUser>.GetPasskeysAsync(TUser user, CancellationToken cancellationToken) => Task.FromResult<IList<UserPasskeyInfo>>([.. PasskeysOf(user).Select(k => k.ToInfo())]);
    Task<TUser?> IUserPasskeyStore<TUser>.FindByPasskeyIdAsync(byte[] credentialId, CancellationToken cancellationToken) => Task.FromResult(FindByPasskey(credentialId));
    Task<UserPasskeyInfo?> IUserPasskeyStore<TUser>.FindPasskeyAsync(TUser user, byte[] credentialId, CancellationToken cancellationToken) => Task.FromResult(PasskeysOf(user).FirstOrDefault(k => k.Has(credentialId))?.ToInfo());

    Task<string> IUserStore<TUser>.GetUserIdAsync(TUser user, CancellationToken cancellationToken) => Task.FromResult(IdOf(user));
    Task<string?> IUserStore<TUser>.GetUserNameAsync(TUser user, CancellationToken cancellationToken) => Task.FromResult<string?>(NameOf(user));
    Task<string?> IUserStore<TUser>.GetNormalizedUserNameAsync(TUser user, CancellationToken cancellationToken) => Task.FromResult<string?>(NameOf(user));
    Task<TUser?> IUserStore<TUser>.FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult(FindWithPasskey(userId));
    Task<TUser?> IUserStore<TUser>.FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<TUser?>(null);

    Task IUserPasskeyStore<TUser>.AddOrUpdatePasskeyAsync(TUser user, UserPasskeyInfo passkey, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IUserPasskeyStore<TUser>.RemovePasskeyAsync(TUser user, byte[] credentialId, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IUserStore<TUser>.SetUserNameAsync(TUser user, string? userName, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IUserStore<TUser>.SetNormalizedUserNameAsync(TUser user, string? normalizedName, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IdentityResult> IUserStore<TUser>.CreateAsync(TUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IdentityResult> IUserStore<TUser>.UpdateAsync(TUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IdentityResult> IUserStore<TUser>.DeleteAsync(TUser user, CancellationToken cancellationToken) => throw new NotSupportedException();

    // It lives as long as the program, whoever asks for the end of it.
    void IDisposable.Dispose() => GC.SuppressFinalize(this);
}
