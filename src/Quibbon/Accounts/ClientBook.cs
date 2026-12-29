using System.Security.Claims;
using System.Security.Cryptography;
using Quibbon.Fleet;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>Somebody whose servers this hub looks after. Their people see these servers, and nothing of the others.</summary>
/// <param name="Id">Stays, and is never used again. A new client with the same name is somebody else.</param>
public sealed record Client(string Id, string Name);

/// <summary>The clients of a hub. Which servers they have is in <see cref="Hub"/>, and their people are in <see cref="AccountBook"/>.</summary>
public sealed class ClientBook(string path)
{
    private const int MostClients = 500, LongestName = 60;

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
    public Client? Rename(string id, string name)
    {
        lock (_lock)
        {
            var i = _clients.FindIndex(c => c.Id == id);
            if (i < 0) return null;
            _clients[i] = _clients[i] with { Name = Checked(name, id) };
            Save();
            return _clients[i];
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
        if (ClientOf(user) is { } client) return hub?.FindOf(client, server)?.Server;
        if (hub is null) return server == Hub.Local ? services.GetRequiredService<LocalServer>() : null;
        return server == Hub.All ? services.GetRequiredService<FleetLead>() : hub.Find(server)?.Server;
    }

    /// <summary>The servers of a hub that somebody sees.</summary>
    public static IReadOnlyList<Member> Members(Hub hub, ClaimsPrincipal user) => ClientOf(user) is { } client ? hub.MembersOf(client) : hub.Members;

    public static TBuilder ForClients<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new ForClients());
}
