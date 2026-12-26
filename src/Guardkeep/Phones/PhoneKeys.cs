using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guardkeep.Phones;

/// <summary>
/// Asks phones for their passkeys. .NET checks the answers. Each question is random, is kept here and not on the phone, works once and for
/// two minutes, and only for the purpose it was asked for: a signature for one proposal cannot approve another, or sign in.
/// </summary>
public sealed class PhoneKeys : IDisposable
{
    // Strangers can ask too, so their questions never take the place of those for a phone that is signed in.
    private const int MaxOpenOfPhones = 200, MaxOpenOfStrangers = 5000;
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    /// <param name="Options">For the browser, as JSON.</param>
    public sealed record Question(string Ticket, string Options);

    private sealed record Asked(string Purpose, string State, DateTimeOffset Until, bool OfPhone);

    private readonly PhoneBook _book;
    private readonly TimeProvider _clock;
    private readonly UserManager<Phone> _phones;
    private readonly PasskeyHandler<Phone> _handler;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Asked> _open = [];

    /// <param name="url">The one address under which phones open the dashboard.</param>
    public PhoneKeys(PhoneBook book, Uri url, TimeProvider clock)
    {
        (_book, _clock) = (book, clock);
        _phones = new UserManager<Phone>(book, Options.Create(new IdentityOptions()), new PasswordHasher<Phone>(), [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<Phone>>.Instance);
        var origin = url.GetLeftPart(UriPartial.Authority);
        _handler = new PasskeyHandler<Phone>(_phones, Options.Create(new IdentityPasskeyOptions
        {
            ServerDomain = url.Host,
            // The phone must check the face, the finger or the code of its screen lock each time.
            UserVerificationRequirement = "required",
            ResidentKeyRequirement = "required",
            AuthenticatorTimeout = Patience,
            ValidateOrigin = o => ValueTask.FromResult(o.Origin == origin && !o.CrossOrigin),
        }));
    }

    public async Task<Question> AskForNewAsync(Phone phone, HttpContext context)
    {
        var options = await _handler.MakeCreationOptionsAsync(new PasskeyUserEntity { Id = phone.Id, Name = phone.Name, DisplayName = $"{Dashboard.Product} ({phone.Name})" }, context);
        return Keep($"add {phone.Id}", options.AttestationState, options.CreationOptionsJson, false);
    }

    /// <returns>Whether the phone is added now.</returns>
    public async Task<bool> AddAsync(Phone phone, string ticket, string credential, HttpContext context)
    {
        if (Take(ticket, $"add {phone.Id}") is not { } state) return false;
        var result = await _handler.PerformAttestationAsync(new PasskeyAttestationContext { HttpContext = context, CredentialJson = credential, AttestationState = state });
        return result.Succeeded && result.Passkey.IsUserVerified && result.UserEntity.Id == phone.Id && _book.Add(phone, result.Passkey);
    }

    /// <param name="phone">The one that must answer, or null for any.</param>
    public async Task<Question> AskAsync(string purpose, Phone? phone, HttpContext context)
    {
        var options = await _handler.MakeRequestOptionsAsync(phone, context);
        return Keep(purpose, options.AssertionState, options.RequestOptionsJson, phone is not null);
    }

    /// <returns>The phone that answered, or null.</returns>
    public async Task<Phone?> CheckAsync(string purpose, string ticket, string credential, HttpContext context)
    {
        if (Take(ticket, purpose) is not { } state) return null;
        var result = await _handler.PerformAssertionAsync(new PasskeyAssertionContext { HttpContext = context, CredentialJson = credential, AssertionState = state });
        if (!result.Succeeded || !result.Passkey.IsUserVerified) return null;
        await ((IUserPasskeyStore<Phone>)_book).AddOrUpdatePasskeyAsync(result.User, result.Passkey, context.RequestAborted);
        return result.User;
    }

    private Question Keep(string purpose, string? state, string options, bool ofPhone)
    {
        var ticket = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _open.Where(o => o.Value.Until < now).Select(o => o.Key).ToList()) _open.Remove(old);
            // The oldest question makes room.
            if (_open.Count(o => o.Value.OfPhone == ofPhone) >= (ofPhone ? MaxOpenOfPhones : MaxOpenOfStrangers)) _open.Remove(_open.Where(o => o.Value.OfPhone == ofPhone).MinBy(o => o.Value.Until).Key);
            _open[ticket] = new Asked(purpose, state ?? "", now + Patience, ofPhone);
        }

        return new Question(ticket, options);
    }

    internal bool IsOpen(string ticket)
    {
        lock (_lock) return _open.ContainsKey(ticket);
    }

    private string? Take(string ticket, string purpose)
    {
        lock (_lock) return _open.Remove(ticket, out var asked) && asked.Purpose == purpose && asked.Until >= _clock.GetUtcNow() ? asked.State : null;
    }

    public void Dispose() => _phones.Dispose();
}
