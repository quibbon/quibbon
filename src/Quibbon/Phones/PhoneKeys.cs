using Quibbon.Entrances;

namespace Quibbon.Phones;

/// <summary>Asks phones for their passkeys. A signature for one proposal cannot approve another, or sign in.</summary>
public sealed class PhoneKeys : PasskeyQuestions<Phone>
{
    private readonly PhoneBook _book;

    /// <param name="book">The phones that may answer.</param>
    /// <param name="url">The one address under which phones open the dashboard.</param>
    public PhoneKeys(PhoneBook book, Uri url, TimeProvider clock) : base(book, url, clock) => _book = book;

    public Task<PasskeyQuestion> AskForNewAsync(Phone phone, HttpContext context) => AskForNewAsync($"add {phone.Id}", phone.Id, phone.Name, false, context);

    /// <returns>Whether the phone is added now.</returns>
    public async Task<bool> AddAsync(Phone phone, string ticket, string credential, HttpContext context) =>
        await NewAsync($"add {phone.Id}", phone.Id, ticket, credential, context) is { } key && _book.Add(phone, key);

    /// <returns>The phone that answered, or null.</returns>
    public async Task<Phone?> CheckAsync(string purpose, string ticket, string credential, HttpContext context) =>
        await AnswerAsync(purpose, ticket, credential, context) is var (phone, key) && _book.Used(phone, key) ? phone : null;
}
