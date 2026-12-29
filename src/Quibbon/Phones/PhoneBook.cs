using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Quibbon.Accounts;

namespace Quibbon.Phones;

/// <param name="Id">The hash of the code with which it was added. It says nothing about its owner.</param>
public sealed record Phone(string Id, string Name);

/// <summary>Where the browser of a phone takes its messages.</summary>
public sealed record PushAddress(string Endpoint, string P256dh, string Auth);

/// <summary>
/// The phones that may open the dashboard. An administrator writes their names and the hashes of their codes next to the settings, which
/// the service cannot change. The service keeps only what a phone brings: its passkey, and where its messages go. What belongs to no phone
/// of the administrator is dropped at the start.
/// </summary>
public sealed class PhoneBook : IUserPasskeyStore<Phone>
{
    private sealed record Key(byte[] Id, byte[] PublicKey, DateTimeOffset At, uint Count, string[] Transports, bool IsVerified, bool CanBeCopied, bool IsCopied);

    private sealed record Entry(string Phone, Key Key, PushAddress? Push);

    private readonly string _path;
    private readonly IReadOnlyList<PhoneSettings> _allowed;
    private readonly TimeProvider _clock;
    private readonly AccountBook? _accounts;
    private readonly Lock _lock = new();
    private readonly List<Entry> _entries;

    public PhoneBook(string path, IReadOnlyList<PhoneSettings> allowed, TimeProvider clock, AccountBook? accounts = null)
    {
        (_path, _allowed, _clock, _accounts) = (path, allowed, clock, accounts);
        _entries = File.Exists(path) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [] : [];
        if (_entries.RemoveAll(e => !_allowed.Any(p => p.Code == e.Phone)) > 0) Save();
    }

    public static string HashOf(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    /// <returns>Null also when it belongs to an account that is gone.</returns>
    public Phone? Find(string id) => Look(id)?.Phone;

    /// <summary>What the phone may do now, and its name for the audit logs. A phone without an account is as good as an administrator, but phones can do less.</summary>
    public (Phone Phone, Role Role, string By, Account? Account)? Look(string id)
    {
        if (_allowed.FirstOrDefault(p => p.Code == id) is not { } allowed) return null;
        var (phone, by) = (new Phone(allowed.Code, allowed.Name), $"phone {allowed.Name}");
        if (allowed.Account.Length == 0) return (phone, Role.Administrator, by, null);
        return _accounts?.Find(allowed.Account) is { } account ? (phone, account.Role, $"{account.Name} ({by})", account) : null;
    }

    /// <summary>Alerts are about all servers, so the phones of clients get none.</summary>
    public bool MayHaveAlerts(string id) => Look(id) is { Account: null or { Client.Length: 0 } };

    /// <summary>The phone that may still be added with this code. A code works once.</summary>
    public Phone? Invited(string code)
    {
        var id = HashOf(code);
        lock (_lock) return _allowed.FirstOrDefault(p => p.Code == id)?.Until > _clock.GetUtcNow() && !_entries.Any(e => e.Phone == id) ? Find(id) : null;
    }

    /// <summary>Those with a passkey.</summary>
    public bool IsAdded(string id)
    {
        lock (_lock) return _entries.Any(e => e.Phone == id) && Find(id) is not null;
    }

    /// <returns>False when the code was used in the meantime.</returns>
    public bool Add(Phone phone, UserPasskeyInfo key)
    {
        lock (_lock)
        {
            if (_entries.Any(e => e.Phone == phone.Id || e.Key.Id.AsSpan().SequenceEqual(key.CredentialId))) return false;
            _entries.Add(new Entry(phone.Id, From(key), null));
            Save();
            return true;
        }
    }

    public IReadOnlyList<(Phone Phone, PushAddress Address)> Receivers
    {
        get
        {
            lock (_lock) return [.. from e in _entries where e.Push is not null let phone = Find(e.Phone) where phone is not null && MayHaveAlerts(e.Phone) select (phone, e.Push)];
        }
    }

    /// <param name="address">Null: no messages any more.</param>
    public void SetPush(string id, PushAddress? address)
    {
        lock (_lock)
        {
            var i = _entries.FindIndex(e => e.Phone == id);
            if (i < 0 || _entries[i].Push == address) return;
            _entries[i] = _entries[i] with { Push = address };
            Save();
        }
    }

    private static Key From(UserPasskeyInfo key) => new(key.CredentialId, key.PublicKey, key.CreatedAt, key.SignCount, key.Transports ?? [], key.IsUserVerified, key.IsBackupEligible, key.IsBackedUp);

    private static UserPasskeyInfo To(Key key) => new(key.Id, key.PublicKey, key.At, key.Count, key.Transports, key.IsVerified, key.CanBeCopied, key.IsCopied, [], []);

    private void Save()
    {
        var next = _path + ".new";
        File.WriteAllText(next, JsonSerializer.Serialize(_entries));
        File.Move(next, _path, overwrite: true);
    }

    // What .NET asks for while it checks a passkey.

    Task IUserPasskeyStore<Phone>.AddOrUpdatePasskeyAsync(Phone user, UserPasskeyInfo passkey, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var i = _entries.FindIndex(e => e.Phone == user.Id && e.Key.Id.AsSpan().SequenceEqual(passkey.CredentialId));
            if (i < 0) throw new InvalidOperationException("A passkey is only added with a code.");
            _entries[i] = _entries[i] with { Key = From(passkey) };
            Save();
        }

        return Task.CompletedTask;
    }

    Task<IList<UserPasskeyInfo>> IUserPasskeyStore<Phone>.GetPasskeysAsync(Phone user, CancellationToken cancellationToken)
    {
        lock (_lock) return Task.FromResult<IList<UserPasskeyInfo>>([.. _entries.Where(e => e.Phone == user.Id).Select(e => To(e.Key))]);
    }

    Task<Phone?> IUserPasskeyStore<Phone>.FindByPasskeyIdAsync(byte[] credentialId, CancellationToken cancellationToken)
    {
        lock (_lock) return Task.FromResult(_entries.FirstOrDefault(e => e.Key.Id.AsSpan().SequenceEqual(credentialId)) is { } entry ? Find(entry.Phone) : null);
    }

    Task<UserPasskeyInfo?> IUserPasskeyStore<Phone>.FindPasskeyAsync(Phone user, byte[] credentialId, CancellationToken cancellationToken)
    {
        lock (_lock) return Task.FromResult(_entries.FirstOrDefault(e => e.Phone == user.Id && e.Key.Id.AsSpan().SequenceEqual(credentialId)) is { } entry ? To(entry.Key) : null);
    }

    Task<string> IUserStore<Phone>.GetUserIdAsync(Phone user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
    Task<string?> IUserStore<Phone>.GetUserNameAsync(Phone user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.Name);
    Task<string?> IUserStore<Phone>.GetNormalizedUserNameAsync(Phone user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.Name);
    Task<Phone?> IUserStore<Phone>.FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult(IsAdded(userId) ? Find(userId) : null);
    Task<Phone?> IUserStore<Phone>.FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<Phone?>(null);

    // Phones are only added and removed by an administrator.
    Task IUserPasskeyStore<Phone>.RemovePasskeyAsync(Phone user, byte[] credentialId, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IUserStore<Phone>.SetUserNameAsync(Phone user, string? userName, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IUserStore<Phone>.SetNormalizedUserNameAsync(Phone user, string? normalizedName, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IdentityResult> IUserStore<Phone>.CreateAsync(Phone user, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IdentityResult> IUserStore<Phone>.UpdateAsync(Phone user, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IdentityResult> IUserStore<Phone>.DeleteAsync(Phone user, CancellationToken cancellationToken) => throw new NotSupportedException();

    // It lives as long as the program, whoever asks for the end of it.
    void IDisposable.Dispose() { }
}
