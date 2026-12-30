using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Quibbon.Entrances;
using Quibbon.Phones;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>A passkey of somebody who belongs to a client.</summary>
/// <param name="Id">Names it in a sign-in and on the page. It is not the id that the device knows.</param>
/// <param name="Name">What the person calls it, such as the device it is on.</param>
public sealed record AccountPasskey(string Id, string Name, KeptPasskey Key, DateTimeOffset AddedAt)
{
    public DateTimeOffset? LastUsed { get; init; }

    /// <summary>The browsers that get alerts, each switched on in a sign-in with this passkey. They end with it.</summary>
    public IReadOnlyList<AlertDevice> Devices { get; init; } = [];
}

/// <summary>Lets one more device of a person add its own passkey. It can do nothing else.</summary>
/// <param name="Id">Names it on the page of the one who made it. It opens nothing.</param>
/// <param name="Hash">Of the code, or empty when it was used or ended.</param>
/// <param name="Stamp">Of the account when it was made.</param>
/// <param name="Passkey">The id of the one that allowed it.</param>
/// <param name="Added">The id of the passkey that it added, or empty.</param>
public sealed record DeviceCode(string Id, string Hash, string Stamp, string Passkey, DateTimeOffset Until, string Added = "");

/// <summary>A browser that gets the alerts of somebody who belongs to a client.</summary>
public sealed record AlertDevice(PushAddress Address, DateTimeOffset AddedAt);

/// <summary>One person of the team, or of a client.</summary>
/// <param name="Id">Stays, and is never used again. A new account with the same name is somebody else.</param>
/// <param name="Stamp">Changes with the password. A sign-in is only good for the stamp it began with.</param>
public sealed record Account(string Id, string Name, Role Role, string Stamp, DateTimeOffset AddedAt)
{
    /// <summary>Empty until the person chose one.</summary>
    public string Password { get; init; } = "";

    /// <summary>The hash of the code with which the person chooses a password, or empty.</summary>
    public string Code { get; init; } = "";
    public DateTimeOffset CodeUntil { get; init; }
    public DateTimeOffset? LastSignIn { get; init; }

    /// <summary>The id of the <see cref="Accounts.Client"/> this person belongs to. Empty: the team, which sees all servers. It never changes.</summary>
    public string Client { get; init; } = "";

    /// <summary>With these, somebody of a client signs in at the address for clients. Nobody of the team has any.</summary>
    public IReadOnlyList<AccountPasskey> Passkeys { get; init; } = [];

    /// <summary>Where alerts about the servers of the client go. An administrator writes it, only for somebody of a client. Empty: nowhere.</summary>
    public string Email { get; init; } = "";

    /// <summary>The person wants alerts there. Nobody else decides that.</summary>
    public bool MailOn { get; init; }

    /// <summary>
    /// Somebody of a client may approve or decline the fixes in <see cref="ClientFixes"/>, at the address for clients. An administrator or an owner of the client decides it. It is no role, so
    /// that a version that does not know it sees somebody who only looks.
    /// </summary>
    public bool MayApprove { get; init; }

    /// <summary>
    /// Somebody of a client runs its servers with <c>fleet.access</c> <c>owner</c>: also chooses what runs by itself and what is watched, and adds people and servers. It always comes with
    /// <see cref="MayApprove"/>. The hub only shows more buttons then, because each of these servers has its own list of whose signature counts.
    /// </summary>
    public bool IsOwner { get; init; }
}

/// <summary>
/// The accounts of a team, on this Quibbon only. Without any, the token of the dashboard is the only way in, as before there were accounts. It stays
/// one, for whoever is root on the server, so nobody can be locked out here.
/// </summary>
public sealed partial class AccountBook : IDisposable
{
    public const int ShortestPassword = 12, LongestPassword = 200, MostPasskeys = 10, MostDevices = 10;
    private const int TriesBeforeWaiting = 5, MostOfOne = 200, MostAccounts = 5000, LongestPasskeyName = 40;
    private static readonly TimeSpan CodeLasts = TimeSpan.FromDays(3), DeviceCodeLasts = TimeSpan.FromMinutes(10), FirstWait = TimeSpan.FromMinutes(1), LongestWait = TimeSpan.FromMinutes(15), Patience = TimeSpan.FromSeconds(10);

    /// <summary>These say in the audit log and in messages that it was no account.</summary>
    private static readonly string[] Reserved = [Dashboard.By, "telegram", "quibbon", "guardkeep", "token", "phone", "hub", "automatic"];

    private sealed record Tries(int Count, DateTimeOffset Until);

    private readonly string _path, _clientsPath;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private readonly List<Account> _accounts;
    private readonly Dictionary<string, Tries> _tries = [];

    /// <summary>One for each account, and only here in memory: a restart ends them, and no file has to know them.</summary>
    private readonly Dictionary<string, DeviceCode> _deviceCodes = [];
    private readonly PasswordHasher<Account> _hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 }));

    /// <summary>One at a time, because each check takes as much of the processor as it can get.</summary>
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly string _nobody;

    public AccountBook(string path, TimeProvider clock)
    {
        (_path, _clientsPath, _clock) = (path, ClientsFileOf(path), clock);
        var wasThere = (File.Exists(path), File.Exists(_clientsPath));
        // Whatever the files say, nobody of a client becomes one of the team, or gets another role.
        _accounts = [.. (OwnFile.Read<List<Account>>(path) ?? []).Where(a => a.Client is "").Select(a => a with { Passkeys = [], Email = "", MailOn = false, MayApprove = false, IsOwner = false }), .. (OwnFile.Read<List<Account>>(_clientsPath) ?? []).Where(a => a.Client is { Length: > 0 }).Select(a => a with { Role = RoleOfClients, Passkeys = [.. (a.Passkeys ?? []).Select(p => p with { Devices = p.Devices ?? [] })], Email = IsEmail(a.Email) ? a.Email : "", IsOwner = a.IsOwner && a.MayApprove })];
        IsLost = wasThere != (File.Exists(path), File.Exists(_clientsPath));
        _nobody = _hasher.HashPassword(null!, NewSecret());
    }

    /// <summary>The file could not be read and was put aside. Nobody has an account now, so only the token is left.</summary>
    public bool IsLost { get; }

    /// <summary>
    /// The people of each client have names of their own, so nobody learns from "this name is taken" who else there is. It needs the address for clients, where people
    /// sign in with a passkey: with a name and a password, there can be only one of each name.
    /// </summary>
    public bool HasNamesPerClient { get; init; }

    /// <summary>What the people of a client may do. Only <see cref="Account.MayApprove"/> lets one of them do a little more.</summary>
    public const Role RoleOfClients = Role.Viewer;

    /// <summary>In a file of their own. Versions without clients would let these accounts see all servers, should somebody go back to one, and they do not know this file.</summary>
    internal static string ClientsFileOf(string path) => Path.ChangeExtension(path, ".clients.json");

    public static string FileIn(string data) => Path.Combine(data, "accounts.json");

    public IReadOnlyList<Account> All
    {
        get
        {
            lock (_lock) return [.. _accounts.OrderBy(a => a.Name, StringComparer.Ordinal)];
        }
    }

    public Account? Find(string id)
    {
        lock (_lock) return _accounts.Find(a => a.Id == id);
    }

    /// <summary>Somebody of the team, if there is one with this name. Two clients may both have somebody with it.</summary>
    public Account? FindByName(string name)
    {
        name = Plain(name);
        lock (_lock) return _accounts.Where(a => a.Name == name).OrderBy(a => a.Client.Length > 0).ThenBy(a => a.Password.Length == 0).FirstOrDefault();
    }

    public IReadOnlyList<Account> Of(string client)
    {
        lock (_lock) return [.. _accounts.Where(a => a.Client == client).OrderBy(a => a.Name, StringComparer.Ordinal)];
    }

    /// <returns>The account, and the code for the person. Only its hash is kept.</returns>
    /// <exception cref="RejectedException">This name or role is not possible.</exception>
    /// <param name="client">The id of the client that the person belongs to. Empty: the team.</param>
    /// <param name="email">Where alerts for the person go, if the person switches them on.</param>
    public (Account Account, string Code) Add(string name, Role role, string client = "", string email = "")
    {
        email = Checked(email, client);
        name = Plain(name);
        if (!Name().IsMatch(name)) throw new RejectedException("A name has small letters, digits, dots and dashes, and at most 30 of them.");
        if (Reserved.Contains(name)) throw new RejectedException("Quibbon uses this name itself. Choose another one.");
        Check(role, client);
        var code = NewSecret();
        lock (_lock)
        {
            if (_accounts.Exists(a => a.Name == name && (!HasNamesPerClient || a.Client == client))) throw new RejectedException("There is already an account with this name.");
            // For each client by itself, so that one cannot use up the places of the others.
            if (_accounts.Count(a => a.Client == client) >= MostOfOne) throw new RejectedException($"There cannot be more than {MostOfOne} accounts.");
            if (_accounts.Count >= MostAccounts) throw new RejectedException("There is no room for more accounts here.");
            var account = new Account(NewSecret(), name, role, NewSecret(), _clock.GetUtcNow()) { Code = HashOf(code), CodeUntil = _clock.GetUtcNow() + CodeLasts, Client = client, Email = email };
            _accounts.Add(account);
            Save();
            return (account, code);
        }
    }

    /// <summary>Counts at once, also for those who are signed in.</summary>
    public Account? SetRole(string id, Role role)
    {
        Check(role);
        return Change(id, a =>
        {
            Check(role, a.Client);
            return a with { Role = role };
        });
    }

    /// <summary>For a forgotten password or a lost device: the password, the passkeys and every sign-in end now.</summary>
    /// <returns>Null when there is no such account.</returns>
    public (Account Account, string Code)? Invite(string id)
    {
        var code = NewSecret();
        return Change(id, a => a with { Password = "", Passkeys = [], Stamp = NewSecret(), Code = HashOf(code), CodeUntil = _clock.GetUtcNow() + CodeLasts }) is { } account ? (account, code) : null;
    }

    public Account? Remove(string id)
    {
        lock (_lock)
        {
            if (_accounts.Find(a => a.Id == id) is not { } account) return null;
            _accounts.Remove(account);
            _tries.Remove(id);
            _deviceCodes.Remove(id);
            Save();
            return account;
        }
    }

    /// <summary>Whose code this is, while it is good.</summary>
    public Account? Invited(string code)
    {
        var hash = HashOf(code.Trim());
        lock (_lock) return _accounts.Find(a => a.Code.Length > 0 && a.Code == hash && a.CodeUntil > _clock.GetUtcNow());
    }

    /// <summary>The person with the code chooses a password. A code works once.</summary>
    /// <returns>Null when the code is not good, or not any more.</returns>
    /// <exception cref="RejectedException">The password is too easy to guess.</exception>
    public async Task<Account?> JoinAsync(string code, string password, CancellationToken cancellation)
    {
        if (Invited(code) is not { } invited) return null;
        Check(password, invited.Name);
        var hash = await AloneAsync(() => _hasher.HashPassword(invited, password), cancellation);
        // Somebody else may have used the code meanwhile.
        return Change(invited.Id, a => a.Code != invited.Code ? null : a with { Password = hash, Code = "", Stamp = NewSecret(), LastSignIn = _clock.GetUtcNow() });
    }

    /// <summary>The person with the code adds the first passkey. A code works once, and only now: a try that failed does not use it up.</summary>
    /// <returns>Null when the code is not good, or not any more, or not of somebody who belongs to a client.</returns>
    public (Account Account, AccountPasskey Passkey)? Join(string code, KeptPasskey key, string name)
    {
        lock (_lock)
        {
            if (Invited(code) is not { Client.Length: > 0 } invited || IsKnown(key.Id)) return null;
            var now = _clock.GetUtcNow();
            var passkey = new AccountPasskey(NewSecret(), NameOf(name), key, now) { LastUsed = now };
            return Change(invited.Id, a => a with { Passkeys = [passkey], Password = "", Code = "", Stamp = NewSecret(), LastSignIn = now }) is { } account ? (account, passkey) : null;
        }
    }

    /// <param name="stamp">Of the sign-in that adds it.</param>
    /// <returns>Null when that sign-in ended meanwhile.</returns>
    /// <exception cref="RejectedException">There are too many, or it is there already.</exception>
    public AccountPasskey? AddPasskey(string id, string stamp, KeptPasskey key, string name)
    {
        lock (_lock)
        {
            var passkey = new AccountPasskey(NewSecret(), NameOf(name), key, _clock.GetUtcNow());
            return Change(id, a =>
            {
                if (a.Client.Length == 0 || a.Stamp != stamp) return null;
                if (a.Passkeys.Count >= MostPasskeys) throw TooManyPasskeys;
                if (IsKnown(key.Id)) throw new RejectedException("This passkey is there already.");
                return a with { Passkeys = [.. a.Passkeys, passkey] };
            }) is null ? null : passkey;
        }
    }

    private static RejectedException TooManyPasskeys => new($"You cannot have more than {MostPasskeys} passkeys. Remove one that you do not use.");

    /// <summary>For another device of the person. The code from before ends now.</summary>
    /// <param name="stamp">Of the sign-in that makes it.</param>
    /// <param name="passkey">The one that confirmed it.</param>
    /// <returns>What is kept, and the code itself, which is not. Null when that sign-in ended meanwhile.</returns>
    /// <exception cref="RejectedException">There is no room for another passkey.</exception>
    public (DeviceCode Kept, string Code)? MakeDeviceCode(string id, string stamp, string passkey)
    {
        lock (_lock)
        {
            if (Find(id) is not { Client.Length: > 0 } account || account.Stamp != stamp || account.Passkeys.All(p => p.Id != passkey)) return null;
            if (account.Passkeys.Count >= MostPasskeys) throw TooManyPasskeys;
            var code = NewSecret();
            return (_deviceCodes[id] = new DeviceCode(NewSecret(), HashOf(code), stamp, passkey, _clock.GetUtcNow() + DeviceCodeLasts), code);
        }
    }

    /// <summary>Whose code for another device this is, while it is good.</summary>
    public Account? OfDeviceCode(string code)
    {
        var hash = HashOf(code.Trim());
        lock (_lock) return _deviceCodes.FirstOrDefault(d => d.Value.Hash == hash) is { Key: { } id, Value: { } kept } && IsOpen(id, kept) ? Find(id) : null;
    }

    /// <returns>The code of the account with this id, whether it can still be used, and the passkey that it added if that is still there. Null when there is a newer one or none.</returns>
    public (DeviceCode Kept, bool IsOpen, AccountPasskey? Added)? DeviceCodeOf(string id, string code)
    {
        lock (_lock) return _deviceCodes.GetValueOrDefault(id) is { } kept && kept.Id == code ? (kept, IsOpen(id, kept), Find(id)?.Passkeys.FirstOrDefault(p => p.Id == kept.Added)) : null;
    }

    public void EndDeviceCode(string id, string code)
    {
        lock (_lock)
            if (DeviceCodeOf(id, code) is var (kept, _, _)) _deviceCodes[id] = kept with { Hash = "" };
    }

    /// <summary>The other device adds its passkey. The code works once, and a try that failed does not use it up.</summary>
    /// <returns>Null when the code is not good, or not any more.</returns>
    /// <exception cref="RejectedException">There are too many, or it is there already.</exception>
    public (Account Account, AccountPasskey Passkey)? JoinDevice(string code, KeptPasskey key, string name)
    {
        lock (_lock)
        {
            if (OfDeviceCode(code) is not { } account || AddPasskey(account.Id, account.Stamp, key, name) is not { } passkey) return null;
            _deviceCodes[account.Id] = _deviceCodes[account.Id] with { Hash = "", Added = passkey.Id };
            // The device is signed in with it at once.
            return UsedPasskey(account.Id, key);
        }
    }

    /// <summary>It ends with a new invitation, and with the passkey that allowed it.</summary>
    private bool IsOpen(string id, DeviceCode code) => code.Hash.Length > 0 && code.Until > _clock.GetUtcNow() && Find(id) is { } account && account.Stamp == code.Stamp && account.Passkeys.Any(p => p.Id == code.Passkey);

    /// <summary>Every sign-in with it ends now.</summary>
    /// <returns>Null when there is no such passkey.</returns>
    /// <exception cref="RejectedException">It is the last one, without which the person could not come back.</exception>
    public AccountPasskey? RemovePasskey(string id, string passkey)
    {
        AccountPasskey? removed = null;
        Change(id, a =>
        {
            if (a.Passkeys.FirstOrDefault(p => p.Id == passkey) is not { } found) return null;
            if (a.Passkeys.Count == 1) throw new RejectedException("This is your only passkey. Add another one first.");
            removed = found;
            return a with { Passkeys = [.. a.Passkeys.Where(p => p != found)] };
        });
        return removed;
    }

    /// <summary>Keeps what changed in a passkey when it was used.</summary>
    /// <returns>Null when it was removed meanwhile.</returns>
    public (Account Account, AccountPasskey Passkey)? UsedPasskey(string id, KeptPasskey key)
    {
        AccountPasskey? used = null;
        var now = _clock.GetUtcNow();
        var account = Change(id, a =>
        {
            if (a.Passkeys.FirstOrDefault(p => p.Key.Has(key.Id)) is not { } found) return null;
            used = found with { Key = key, LastUsed = now };
            return a with { Passkeys = [.. a.Passkeys.Select(p => p == found ? used : p)] };
        });
        return account is null ? null : (account, used!);
    }

    public Account? FindByPasskey(byte[] key)
    {
        lock (_lock) return _accounts.Find(a => a.Passkeys.Any(p => p.Key.Has(key)));
    }

    /// <param name="email">Empty: none.</param>
    /// <returns>Null when there is no such account.</returns>
    /// <exception cref="RejectedException">This is no address, or the person is one of the team.</exception>
    public Account? SetEmail(string id, string email) => Change(id, a =>
    {
        email = Checked(email, a.Client);
        // A new address may be a wrong one, so the person says again that alerts may go there.
        return a.Email == email ? a : a with { Email = email, MailOn = false };
    });

    /// <returns>Null when there is no such account.</returns>
    /// <exception cref="RejectedException">The person is one of the team, whose role says it.</exception>
    public Account? SetMayApprove(string id, bool may, bool isOwner = false) => Change(id, a => a.Client.Length == 0 ? throw new RejectedException("This is only for the people of a client. For your team, choose a role.") : a with { MayApprove = may, IsOwner = may && isOwner });

    /// <summary>What the person chose.</summary>
    /// <returns>Null when there is no address.</returns>
    public Account? SetMail(string id, bool on) => Change(id, a => a is { Client.Length: > 0, Email.Length: > 0 } ? a with { MailOn = on } : null);

    /// <param name="stamp">Of the sign-in that adds it.</param>
    /// <param name="passkey">The one of that sign-in.</param>
    /// <returns>Null when that sign-in ended meanwhile.</returns>
    /// <exception cref="RejectedException">There are too many.</exception>
    public Account? AddDevice(string id, string stamp, string passkey, PushAddress address)
    {
        lock (_lock)
        {
            if (_accounts.Find(a => a.Id == id) is not { Client.Length: > 0 } account || account.Stamp != stamp || account.Passkeys.All(p => p.Id != passkey)) return null;
            if (Without(account, address.Endpoint).Passkeys.Sum(p => p.Devices.Count) >= MostDevices) throw new RejectedException($"You cannot have alerts in more than {MostDevices} browsers. Switch them off in one that you do not use.");
            // Whoever used this browser before gets nothing here any more.
            for (var i = 0; i < _accounts.Count; i++) _accounts[i] = Without(_accounts[i], address.Endpoint);
            return Change(id, a => a with { Passkeys = [.. a.Passkeys.Select(p => p.Id == passkey ? p with { Devices = [.. p.Devices, new AlertDevice(address, _clock.GetUtcNow())] } : p)] });
        }
    }

    public Account? RemoveDevice(string id, string endpoint) => Change(id, a => Without(a, endpoint));

    private static Account Without(Account account, string endpoint) => account.Passkeys.Any(p => p.Devices.Any(d => d.Address.Endpoint == endpoint))
        ? account with { Passkeys = [.. account.Passkeys.Select(p => p with { Devices = [.. p.Devices.Where(d => d.Address.Endpoint != endpoint)] })] } : account;

    private static string Checked(string email, string client)
    {
        email = email.Trim();
        if (email.Length == 0) return "";
        if (client.Length == 0) throw new RejectedException("Only the people of a client have an e-mail address here. Alerts for your team go where the settings say.");
        return IsEmail(email) ? email : throw new RejectedException("This is not an e-mail address, such as anna@example.com.");
    }

    /// <summary>One plain address, without a name, quotes, comments or anything else that a mail server could read in another way.</summary>
    internal static bool IsEmail(string? email) => email is { Length: <= 254 } && Email().IsMatch(email);

    private bool IsKnown(byte[] key) => FindByPasskey(key) is not null;

    private static string NameOf(string name) => Text.OneLine(name, LongestPasskeyName).Trim() is { Length: > 0 } given ? given : "Passkey";

    /// <summary>Whether this is the password of the account. After some wrong ones, even the right one has to wait.</summary>
    /// <param name="locked">Hears when too many were wrong, once each time.</param>
    /// <exception cref="RejectedException">Too many others are asking.</exception>
    public async Task<Account?> CheckAsync(string name, string password, Action<Account>? locked, CancellationToken cancellation)
    {
        // Before the work, and without saying so: a long text would only cost time.
        if (password.Length > LongestPassword) return null;
        var (account, isRight, isLocked) = await AloneAsync<(Account?, bool, bool)>(() =>
        {
            var found = FindByName(name);
            // The answer takes as long when there is no such account, or it waits, so that nobody learns which names there are.
            var result = _hasher.VerifyHashedPassword(found!, found is { Password.Length: > 0 } ? found.Password : _nobody, password);
            if (found is not { Password.Length: > 0 }) return (null, false, false);
            lock (_lock)
            {
                var (now, tries) = (_clock.GetUtcNow(), _tries.GetValueOrDefault(found.Id));
                if (tries?.Until > now) return (found, false, false);
                if (result != PasswordVerificationResult.Failed)
                {
                    _tries.Remove(found.Id);
                    return (found, true, false);
                }

                var count = (tries?.Count ?? 0) + 1;
                var wait = count < TriesBeforeWaiting ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Min(LongestWait.Ticks, FirstWait.Ticks << Math.Min(count - TriesBeforeWaiting, 10)));
                _tries[found.Id] = new Tries(count, now + wait);
                return (found, false, count == TriesBeforeWaiting);
            }
        }, cancellation);
        if (isLocked) locked?.Invoke(account!);
        // It may have been removed or changed while this took its time.
        return isRight && Find(account!.Id) is { } still && still.Stamp == account.Stamp ? still : null;
    }

    public void SignedIn(string id) => Change(id, a => a with { LastSignIn = _clock.GetUtcNow() });

    /// <summary>Ends all other sign-ins of the account.</summary>
    /// <returns>Null when the old password is wrong.</returns>
    /// <exception cref="RejectedException">The new one is too easy to guess.</exception>
    public async Task<Account?> ChangePasswordAsync(Account account, string old, string password, Action<Account>? locked, CancellationToken cancellation)
    {
        Check(password, account.Name);
        if (await CheckAsync(account.Name, old, locked, cancellation) is not { } checkedNow || checkedNow.Id != account.Id) return null;
        var hash = await AloneAsync(() => _hasher.HashPassword(account, password), cancellation);
        return Change(account.Id, a => a.Stamp != checkedNow.Stamp ? null : a with { Password = hash, Code = "", Stamp = NewSecret() });
    }

    private async Task<T> AloneAsync<T>(Func<T> work, CancellationToken cancellation)
    {
        if (!await _checking.WaitAsync(Patience, cancellation)) throw new RejectedException("Too many sign-ins at the same time. Try again in a moment.");
        try
        {
            return await Task.Run(work, CancellationToken.None);
        }
        finally
        {
            _checking.Release();
        }
    }

    private Account? Change(string id, Func<Account, Account?> change)
    {
        lock (_lock)
        {
            var i = _accounts.FindIndex(a => a.Id == id);
            if (i < 0 || change(_accounts[i]) is not { } changed) return null;
            _accounts[i] = changed;
            Save();
            return changed;
        }
    }

    private void Save()
    {
        Write(_path, a => a.Client.Length == 0);
        if (File.Exists(_clientsPath) || _accounts.Exists(a => a.Client.Length > 0)) Write(_clientsPath, a => a.Client.Length > 0);

        void Write(string path, Func<Account, bool> which)
        {
            OwnFile.Write(path, _accounts.Where(which).ToList());
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public void Dispose() => _checking.Dispose();

    private static void Check(Role role, string client = "")
    {
        if (!Enum.IsDefined(role)) throw new RejectedException("There is no such role.");
        if (client.Length > 0 && role != RoleOfClients) throw new RejectedException("The people of a client can only look.");
    }

    private static void Check(string password, string name)
    {
        if (password.Length is < ShortestPassword or > LongestPassword) throw new RejectedException($"A password needs at least {ShortestPassword} characters, and at most {LongestPassword}. A few words in a row are fine.");
        if (password.Distinct().Count() < 5 || password.Replace(name, "", StringComparison.OrdinalIgnoreCase).Length < 8) throw new RejectedException("This password is too easy to guess.");
    }

    private static string Plain(string name) => name.Trim().ToLowerInvariant();

    private static string NewSecret() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    private static string HashOf(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    [GeneratedRegex(@"\A(?=[^@]{1,64}@)[A-Za-z0-9_%+-]+(\.[A-Za-z0-9_%+-]+)*@([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z][A-Za-z0-9-]{0,61}[A-Za-z0-9]\z")]
    private static partial Regex Email();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.-]{0,29}\z")]
    private static partial Regex Name();
}
