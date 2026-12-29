using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Quibbon.Accounts;
using Quibbon.Entrances;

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
public sealed class PhoneBook : PasskeyStore<Phone>
{
    private sealed record Entry(string Phone, KeptPasskey Key, PushAddress? Push);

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
            if (_entries.Any(e => e.Phone == phone.Id || e.Key.Has(key.CredentialId))) return false;
            _entries.Add(new Entry(phone.Id, KeptPasskey.From(key), null));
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

    private void Save()
    {
        var next = _path + ".new";
        File.WriteAllText(next, JsonSerializer.Serialize(_entries));
        File.Move(next, _path, overwrite: true);
    }

    /// <summary>Keeps what changed in the passkey when it was used.</summary>
    /// <returns>False when the phone was removed in the meantime.</returns>
    public bool Used(Phone phone, UserPasskeyInfo key)
    {
        lock (_lock)
        {
            var i = _entries.FindIndex(e => e.Phone == phone.Id && e.Key.Has(key.CredentialId));
            if (i < 0) return false;
            _entries[i] = _entries[i] with { Key = KeptPasskey.From(key) };
            Save();
            return true;
        }
    }

    protected override string IdOf(Phone user) => user.Id;

    protected override string NameOf(Phone user) => user.Name;

    protected override Phone? FindWithPasskey(string id) => IsAdded(id) ? Find(id) : null;

    protected override Phone? FindByPasskey(byte[] key)
    {
        lock (_lock) return _entries.FirstOrDefault(e => e.Key.Has(key)) is { } entry ? Find(entry.Phone) : null;
    }

    protected override IReadOnlyList<KeptPasskey> PasskeysOf(Phone user)
    {
        lock (_lock) return [.. _entries.Where(e => e.Phone == user.Id).Select(e => e.Key)];
    }
}
