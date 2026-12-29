using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Quibbon.Entrances;

/// <param name="Options">For the browser, as JSON.</param>
public sealed record PasskeyQuestion(string Ticket, string Options);

/// <summary>
/// Asks browsers for their passkeys. .NET checks the answers. Each question is random, is kept here and not in the browser, works once and for
/// two minutes, and only for the purpose it was asked for: a signature for one purpose is worth nothing for another.
/// </summary>
public class PasskeyQuestions<TUser> : IDisposable where TUser : class
{
    // Strangers can ask too, so their questions never take the place of those for somebody who is signed in.
    private const int MaxOpenOfKnown = 200, MaxOpenOfStrangers = 5000;
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private sealed record Asked(string Purpose, string State, DateTimeOffset Until, bool IsKnown);

    private readonly TimeProvider _clock;
    private readonly UserManager<TUser> _users;
    private readonly PasskeyHandler<TUser> _handler;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Asked> _open = [];

    /// <param name="url">The one address where these passkeys are good.</param>
    public PasskeyQuestions(PasskeyStore<TUser> store, Uri url, TimeProvider clock)
    {
        _clock = clock;
        _users = new UserManager<TUser>(store, Options.Create(new IdentityOptions()), new PasswordHasher<TUser>(), [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<TUser>>.Instance);
        var origin = url.GetLeftPart(UriPartial.Authority);
        _handler = new PasskeyHandler<TUser>(_users, Options.Create(new IdentityPasskeyOptions
        {
            ServerDomain = url.Host,
            // The device must check the face, the finger or the code of its screen lock each time.
            UserVerificationRequirement = "required",
            ResidentKeyRequirement = "required",
            AuthenticatorTimeout = Patience,
            ValidateOrigin = o => ValueTask.FromResult(o.Origin == origin && !o.CrossOrigin),
        }));
    }

    /// <summary>Asks the browser to make a passkey.</summary>
    /// <param name="id">Of the one who gets it.</param>
    /// <param name="isKnown">Whether somebody asks who is signed in.</param>
    public async Task<PasskeyQuestion> AskForNewAsync(string purpose, string id, string name, bool isKnown, HttpContext context)
    {
        var options = await _handler.MakeCreationOptionsAsync(new PasskeyUserEntity { Id = id, Name = name, DisplayName = $"{Dashboard.Product} ({name})" }, context);
        return Keep(purpose, options.AttestationState, options.CreationOptionsJson, isKnown);
    }

    /// <returns>The new passkey, which is not kept yet, or null.</returns>
    public async Task<UserPasskeyInfo?> NewAsync(string purpose, string id, string ticket, string credential, HttpContext context)
    {
        if (Take(ticket, purpose) is not { } state) return null;
        var result = await _handler.PerformAttestationAsync(new PasskeyAttestationContext { HttpContext = context, CredentialJson = credential, AttestationState = state });
        return result.Succeeded && result.Passkey.IsUserVerified && result.UserEntity.Id == id ? result.Passkey : null;
    }

    /// <param name="user">The one that must answer, or null for any.</param>
    public async Task<PasskeyQuestion> AskAsync(string purpose, TUser? user, HttpContext context)
    {
        var options = await _handler.MakeRequestOptionsAsync(user, context);
        return Keep(purpose, options.AssertionState, options.RequestOptionsJson, user is not null);
    }

    /// <returns>Who answered, and the passkey as it is now, or null.</returns>
    protected async Task<(TUser User, UserPasskeyInfo Passkey)?> AnswerAsync(string purpose, string ticket, string credential, HttpContext context)
    {
        if (Take(ticket, purpose) is not { } state) return null;
        var result = await _handler.PerformAssertionAsync(new PasskeyAssertionContext { HttpContext = context, CredentialJson = credential, AssertionState = state });
        return result.Succeeded && result.Passkey.IsUserVerified ? (result.User, result.Passkey) : null;
    }

    private PasskeyQuestion Keep(string purpose, string? state, string options, bool isKnown)
    {
        var ticket = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _open.Where(o => o.Value.Until < now).Select(o => o.Key).ToList()) _open.Remove(old);
            // The oldest question makes room.
            if (_open.Count(o => o.Value.IsKnown == isKnown) >= (isKnown ? MaxOpenOfKnown : MaxOpenOfStrangers)) _open.Remove(_open.Where(o => o.Value.IsKnown == isKnown).MinBy(o => o.Value.Until).Key);
            _open[ticket] = new Asked(purpose, state ?? "", now + Patience, isKnown);
        }

        return new PasskeyQuestion(ticket, options);
    }

    internal bool IsOpen(string ticket)
    {
        lock (_lock) return _open.ContainsKey(ticket);
    }

    private string? Take(string ticket, string purpose)
    {
        lock (_lock) return _open.Remove(ticket, out var asked) && asked.Purpose == purpose && asked.Until >= _clock.GetUtcNow() ? asked.State : null;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _users.Dispose();
    }
}
