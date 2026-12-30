using Quibbon.Entrances;

namespace Quibbon.Accounts;

/// <summary>The people who may use the address for clients, for .NET to check their passkeys. Somebody of the team is nobody here.</summary>
public sealed class ClientPeople(AccountBook book, ClientBook clients) : PasskeyStore<Account>
{
    /// <returns>Null unless the account and its client are still there.</returns>
    public Account? Find(string id) => Checked(book.Find(id));

    public Account? Invited(string code) => Checked(book.Invited(code));

    /// <returns>Null also when the access of the client is over.</returns>
    public Account? OfDeviceCode(string code) => Checked(book.OfDeviceCode(code)) is { } account && clients.HasAccess(account.Client) ? account : null;

    private Account? Checked(Account? account) => account is { Client.Length: > 0 } && clients.Find(account.Client) is not null ? account : null;

    protected override string IdOf(Account user) => user.Id;
    protected override string NameOf(Account user) => user.Name;
    protected override Account? FindWithPasskey(string id) => Find(id) is { Passkeys.Count: > 0 } account ? account : null;
    protected override Account? FindByPasskey(byte[] key) => Checked(book.FindByPasskey(key));

    // From the book and not from the account that was handed in, because one may have been removed since.
    protected override IReadOnlyList<KeptPasskey> PasskeysOf(Account user) => [.. (Find(user.Id)?.Passkeys ?? []).Select(p => p.Key)];
}

/// <summary>Asks the people of clients for their passkeys.</summary>
public sealed class ClientKeys : PasskeyQuestions<Account>
{
    private readonly AccountBook _book;

    /// <param name="book">Where their passkeys are kept.</param>
    /// <param name="people">Who may answer.</param>
    /// <param name="url">The one address where clients sign in.</param>
    public ClientKeys(AccountBook book, ClientPeople people, Uri url, TimeProvider clock) : base(people, url, clock) => _book = book;

    /// <returns>Who answered, and with which passkey, or null.</returns>
    public async Task<(Account Account, AccountPasskey Passkey)?> CheckAsync(string purpose, string ticket, string credential, HttpContext context) =>
        await AnswerAsync(purpose, ticket, credential, context) is var (account, key) ? _book.UsedPasskey(account.Id, KeptPasskey.From(key)) : null;
}
