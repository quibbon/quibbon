using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Quibbon.Entrances;

/// <param name="Options">For the browser, as JSON.</param>
public sealed record PasskeyQuestion(string Ticket, string Options);

/// <summary>
/// Asks browsers for their passkeys. .NET checks the answers. Each question is random, works once and for two minutes, and only for the
/// purpose it was asked for: a signature for one purpose is worth nothing for another. The browser brings the question back in its ticket, sealed with a key that only
/// this process has. So nothing is kept for somebody who only asks, however many they are.
/// </summary>
public class PasskeyQuestions<TUser> : IDisposable where TUser : class
{
    private const int Nonce = 12, Tag = 16, LongestTicket = 16 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private sealed record Asked(string Id, string Purpose, string State, DateTimeOffset Until);

    private readonly TimeProvider _clock;
    private readonly UserManager<TUser> _users;
    private readonly PasskeyHandler<TUser> _handler;
    private readonly Lock _lock = new();
    private readonly AesGcm _seal = new(RandomNumberGenerator.GetBytes(32), AesGcm.TagByteSizes.MaxSize);

    /// <summary>The questions that were answered rightly, for as long as they would still be good.</summary>
    private readonly Dictionary<string, DateTimeOffset> _used = [];

    /// <param name="url">The one address where these passkeys are good.</param>
    /// <param name="domain">For which they are made, if not only for that address. Then other pages below it can ask for them too.</param>
    public PasskeyQuestions(PasskeyStore<TUser> store, Uri url, TimeProvider clock, string? domain = null)
    {
        _clock = clock;
        _users = new UserManager<TUser>(store, Options.Create(new IdentityOptions()), new PasswordHasher<TUser>(), [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<TUser>>.Instance);
        var origin = url.GetLeftPart(UriPartial.Authority);
        _handler = new PasskeyHandler<TUser>(_users, Options.Create(new IdentityPasskeyOptions
        {
            ServerDomain = domain ?? url.Host,
            // The servers of owners check signatures themselves, and know these two.
            IsAllowedAlgorithm = a => a is PasskeyKey.Es256 or PasskeyKey.Rs256,
            // The device must check the face, the finger or the code of its screen lock each time.
            UserVerificationRequirement = "required",
            ResidentKeyRequirement = "required",
            AuthenticatorTimeout = Patience,
            ValidateOrigin = o => ValueTask.FromResult(o.Origin == origin && !o.CrossOrigin),
        }));
    }

    /// <summary>Asks the browser to make a passkey.</summary>
    /// <param name="id">Of the one who gets it.</param>
    public async Task<PasskeyQuestion> AskForNewAsync(string purpose, string id, string name, HttpContext context)
    {
        var options = await _handler.MakeCreationOptionsAsync(new PasskeyUserEntity { Id = id, Name = name, DisplayName = $"{Dashboard.Product} ({name})" }, context);
        return Ask(purpose, options.AttestationState, options.CreationOptionsJson);
    }

    /// <returns>The new passkey, which is not kept yet, or null.</returns>
    public async Task<UserPasskeyInfo?> NewAsync(string purpose, string id, string ticket, string credential, HttpContext context)
    {
        if (Open(ticket, purpose) is not { } asked) return null;
        var result = await _handler.PerformAttestationAsync(new PasskeyAttestationContext { HttpContext = context, CredentialJson = credential, AttestationState = asked.State });
        return result.Succeeded && result.Passkey.IsUserVerified && result.UserEntity.Id == id && Use(asked) ? result.Passkey : null;
    }

    /// <param name="user">The one that must answer, or null for any.</param>
    public async Task<PasskeyQuestion> AskAsync(string purpose, TUser? user, HttpContext context)
    {
        var options = await _handler.MakeRequestOptionsAsync(user, context);
        return Ask(purpose, options.AssertionState, options.RequestOptionsJson);
    }

    /// <returns>Who answered, and the passkey as it is now, or null.</returns>
    protected async Task<(TUser User, UserPasskeyInfo Passkey)?> AnswerAsync(string purpose, string ticket, string credential, HttpContext context)
    {
        if (Open(ticket, purpose) is not { } asked) return null;
        var result = await _handler.PerformAssertionAsync(new PasskeyAssertionContext { HttpContext = context, CredentialJson = credential, AssertionState = asked.State });
        return result.Succeeded && result.Passkey.IsUserVerified && Use(asked) ? (result.User, result.Passkey) : null;
    }

    private PasskeyQuestion Ask(string purpose, string? state, string options)
    {
        var text = JsonSerializer.SerializeToUtf8Bytes(new Asked(RandomNumberGenerator.GetHexString(32, lowercase: true), purpose, state ?? "", _clock.GetUtcNow() + Patience));
        var ticket = new byte[Nonce + Tag + text.Length];
        RandomNumberGenerator.Fill(ticket.AsSpan(0, Nonce));
        lock (_lock) _seal.Encrypt(ticket.AsSpan(0, Nonce), text, ticket.AsSpan(Nonce + Tag), ticket.AsSpan(Nonce, Tag));
        return new PasskeyQuestion(Base64Url.EncodeToString(ticket), options);
    }

    /// <returns>The question, or null when it is not from here, for something else, or too old.</returns>
    private Asked? Open(string ticket, string purpose)
    {
        if (ticket.Length > LongestTicket || !Base64Url.IsValid(ticket)) return null;
        var bytes = Base64Url.DecodeFromChars(ticket);
        if (bytes.Length <= Nonce + Tag) return null;
        var text = new byte[bytes.Length - Nonce - Tag];
        try
        {
            lock (_lock) _seal.Decrypt(bytes.AsSpan(0, Nonce), bytes.AsSpan(Nonce + Tag), bytes.AsSpan(Nonce, Tag), text);
        }
        catch (CryptographicException)
        {
            return null;
        }

        return JsonSerializer.Deserialize<Asked>(text) is { } asked && asked.Purpose == purpose && asked.Until >= _clock.GetUtcNow() ? asked : null;
    }

    /// <summary>After the answer was found right, so only somebody with a passkey or an invitation can fill this.</summary>
    /// <returns>False when it was used before, also at the same moment.</returns>
    private bool Use(Asked asked)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _used.Where(u => u.Value < now).Select(u => u.Key).ToList()) _used.Remove(old);
            return asked.Until >= now && _used.TryAdd(asked.Id, asked.Until);
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _users.Dispose();
        _seal.Dispose();
    }
}
