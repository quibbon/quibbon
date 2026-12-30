using System.Security.Claims;
using System.Security.Cryptography;
using Quibbon.Fleet;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>Somebody whose servers this hub looks after. Their people see these servers, and nothing of the others.</summary>
/// <param name="Id">Stays, and is never used again. A new client with the same name is somebody else.</param>
public sealed record Client(string Id, string Name)
{
    /// <summary>How many servers it may have. Null: as many as you like. It may have more from before.</summary>
    public int? MostServers { get; init; }

    /// <summary>How much the LLM of the hub does for its servers in a month, in counted tokens. Null: no limit. 0: nothing.</summary>
    public long? MonthlyAi { get; init; }

    /// <summary>The last day on which the client has access, in UTC, for example of a trial. Null: it does not end.</summary>
    public DateOnly? LastDay { get; init; }

    /// <summary>Until when the team may look into its servers, on a hub for customers. An owner of the client decides it.</summary>
    public DateTimeOffset? TeamLooksUntil { get; init; }

    /// <summary>On a hub for customers: it had an owner with a passkey once. From then on, the team lets nobody in there, also not when all its people are gone.</summary>
    public bool IsOwned { get; init; }

    /// <summary>What an administrator granted on top, for one month.</summary>
    public AiExtra? Extra { get; init; }

    /// <summary>What it may use in a month, or null when there is no limit.</summary>
    public long? AmountIn(string month) => MonthlyAi is { } amount ? amount + (Extra?.Month == month ? Extra.Amount : 0) : null;
}

/// <param name="Month">Such as <c>2027-01</c>, in UTC.</param>
public sealed record AiExtra(string Month, long Amount);

/// <summary>The clients of a hub. Which servers they have is in <see cref="Hub"/>, and their people are in <see cref="AccountBook"/>.</summary>
public sealed class ClientBook(string path, TimeProvider clock)
{
    private const int MostClients = 500, LongestName = 60, MostServers = 100_000;
    private const int MostDaysOfLooking = 30;
    private const long MostAi = 1_000_000_000_000_000;

    private readonly Lock _lock = new();
    private readonly List<Client> _clients = OwnFile.Read<List<Client>>(path) ?? [];

    public static string FileIn(string data) => Path.Combine(data, "clients.json");

    public IReadOnlyList<Client> All
    {
        get
        {
            lock (_lock) return [.. _clients.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    public Client? Find(string id)
    {
        lock (_lock) return _clients.Find(c => c.Id == id);
    }

    /// <exception cref="RejectedException">This name is not possible.</exception>
    public Client Add(string name)
    {
        lock (_lock)
        {
            if (_clients.Count >= MostClients) throw new RejectedException($"There cannot be more than {MostClients} clients.");
            var client = new Client(RandomNumberGenerator.GetHexString(32, lowercase: true), Checked(name, ""));
            _clients.Add(client);
            Save();
            return client;
        }
    }

    /// <returns>Null when there is no such client.</returns>
    /// <exception cref="RejectedException">This name is not possible.</exception>
    public Client? Rename(string id, string name) => Change(id, c => c with { Name = Checked(name, id) });

    /// <param name="servers">Null: no limit. It may be below what the client has, which takes nothing away.</param>
    /// <param name="ai">Counted tokens in a month. Null: no limit.</param>
    /// <returns>Null when there is no such client.</returns>
    /// <exception cref="RejectedException">These numbers are not possible.</exception>
    /// <param name="lastDay">Null: the access does not end.</param>
    public Client? SetLimits(string id, int? servers, long? ai, DateOnly? lastDay = null)
    {
        if (lastDay is { Year: < 2020 or > 2999 }) throw new RejectedException("This is not a possible last day.");
        if (servers is < 0 or > MostServers || ai is < 0 or > MostAi) throw new RejectedException("A limit is a number from 0 on, or empty for none.");
        return Change(id, c => c with { MostServers = servers, MonthlyAi = ai, LastDay = lastDay });
    }

    /// <summary>Adds to the amount of one month. What is granted twice counts twice.</summary>
    /// <returns>Null when there is no such client.</returns>
    /// <exception cref="RejectedException">There is nothing to add to, or the number is not possible.</exception>
    public Client? Grant(string id, string month, long amount) => Change(id, c =>
    {
        if (c.MonthlyAi is null) throw new RejectedException("This client has no monthly limit, so there is nothing to grant.");
        var sum = (c.Extra?.Month == month ? c.Extra.Amount : 0) + amount;
        return amount > 0 && sum is > 0 and <= MostAi ? c with { Extra = new AiExtra(month, sum) } : throw new RejectedException("Grant a number above 0.");
    });

    /// <summary>Whether the client is there and its last day is not over. After it, its people see no server and get no alerts, and the hub gives no AI. The team goes on as before.</summary>
    public bool HasAccess(string id) => Find(id) is { } client && (client.LastDay is not { } last || Today <= last);

    public bool LetsTeamLook(string id) => Find(id)?.TeamLooksUntil > clock.GetUtcNow();

    /// <summary>See <see cref="Client.IsOwned"/>.</summary>
    public void Own(string id) => Change(id, c => c with { IsOwned = true });

    /// <param name="days">From now on. 0: not any more.</param>
    /// <returns>Null when there is no such client.</returns>
    /// <exception cref="RejectedException">That is too long.</exception>
    public Client? LetTeamLook(string id, int days) => days is < 0 or > MostDaysOfLooking ? throw new RejectedException($"This is possible for {MostDaysOfLooking} days at most.")
        : Change(id, c => c with { TeamLooksUntil = days == 0 ? null : clock.GetUtcNow().AddDays(days) });

    /// <summary>In UTC.</summary>
    public DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    private Client? Change(string id, Func<Client, Client> change)
    {
        lock (_lock)
        {
            var i = _clients.FindIndex(c => c.Id == id);
            if (i < 0) return null;
            var changed = change(_clients[i]);
            if (changed == _clients[i]) return changed;
            _clients[i] = changed;
            Save();
            return changed;
        }
    }

    public Client? Remove(string id)
    {
        lock (_lock)
        {
            if (_clients.Find(c => c.Id == id) is not { } client) return null;
            _clients.Remove(client);
            Save();
            return client;
        }
    }

    private string Checked(string name, string id)
    {
        name = Text.OneLine(name, LongestName).Trim();
        if (name.Length == 0) throw new RejectedException("Give the client a name.");
        if (_clients.Exists(c => c.Id != id && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new RejectedException("There is already a client with this name.");
        return name;
    }

    private void Save() => OwnFile.Write(path, _clients);
}

/// <summary>That a route is also there for the people of a client.</summary>
public sealed record ForClients;

/// <summary>
/// The one place that decides which servers somebody reaches. <see cref="Rights"/> says what a person may do, and this says where. The people of the
/// team reach every server. The people of a client reach only its servers, and only routes that say they are for clients, so that something new is never open to them by accident.
/// </summary>
public static class Reach
{
    internal const string ClientId = "client";

    public const string Refusal = "This is only for the people who run this Quibbon.";

    /// <returns>Null: somebody of the team.</returns>
    public static string? ClientOf(ClaimsPrincipal user) => user.FindFirstValue(ClientId);

    public static bool IsClient(ClaimsPrincipal user) => ClientOf(user) is not null;

    internal static Claim[] ClaimsOf(Account account) => account.Client.Length > 0 ? [new Claim(ClientId, account.Client)] : [];

    /// <summary>A server by its name. For the people of a client, one of somebody else is the same as none.</summary>
    public static IServer? Find(IServiceProvider services, ClaimsPrincipal user, string server)
    {
        var hub = services.GetService<Hub>();
        // All servers together, and the hub's own, belong to no client.
        if (ClientOf(user) is { } client) return HasAccess(services, client) ? hub?.FindOf(client, server)?.Server : null;
        if (hub is null) return server == Hub.Local ? services.GetRequiredService<LocalServer>() : null;
        if (hub.IsClosed(server)) return null;
        return server == Hub.All ? services.GetRequiredService<FleetLead>() : hub.Find(server)?.Server;
    }

    /// <summary>Why somebody of the team may not do this on a hub for customers, or null. Whatever is more than looking is refused, also when the server itself would allow it.</summary>
    public static string? WhyNot(IServiceProvider services, ClaimsPrincipal user, string server, ServerOperation operation) =>
        IsClient(user) || services.GetService<Hub>() is not { } hub || !hub.IsTheirs(server) ? null
        : hub.IsClosed(server) ? "The customer has not allowed you to look into this server. An owner there can, for some days, under \"People\"."
        : Rights.For(operation) != Role.Viewer ? Hub.OnlyLooks : null;

    /// <summary>The servers of a hub that somebody sees.</summary>
    public static IReadOnlyList<Member> Members(IServiceProvider services, Hub hub, ClaimsPrincipal user) => ClientOf(user) is not { } client ? hub.Members : HasAccess(services, client) ? hub.MembersOf(client) : [];

    /// <summary>Without the list of the clients, nobody knows, so nothing is shown.</summary>
    private static bool HasAccess(IServiceProvider services, string client) => services.GetService<ClientBook>()?.HasAccess(client) == true;

    public static TBuilder ForClients<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new ForClients());
}
