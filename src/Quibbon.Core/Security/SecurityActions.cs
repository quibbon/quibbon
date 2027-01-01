using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Platform;

namespace Quibbon.Security;

/// <summary>Remembers that a new way into the server is meant to be there. Quibbon offers it by itself with every such problem.</summary>
public sealed class AcceptChangeAction(SecurityWatch watch, KnownAccess known) : IServerAction
{
    public const string ActionName = "accept_change", Change = "change";

    public string Name => ActionName;
    public string Description => "Confirms that a new account, administrator, SSH key, sudo rule or open port is intended, so that it is no problem any more. Only a person can know that.";
    public bool AlwaysAsks => true;
    public bool OnlyRemembers => true;
    public IReadOnlyList<Parameter> Parameters => [new(Change, "What is new, such as account:bob or port:8080")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var fresh = (await watch.NewAsync(cancellation)).New.Where(f => f.Subject == arguments[Change]).ToList();
        if (fresh.Count == 0) throw new RejectedException($"There is nothing new about '{Text.OneLine(arguments[Change], 80)}'.");
        // It names each of them, so that one that is added meanwhile is not accepted unseen.
        return new ActionPlan($"Confirm that this is intended:\n{string.Join('\n', fresh.Select(f => $"- {f.Text}"))}", _ =>
        {
            known.Accept(fresh);
            return Task.FromResult("Quibbon knows this now.");
        });
    }
}

public sealed class LockAccountAction(IAccess reader, ServerChanges changes, KnownAccess known) : IServerAction
{
    public string Name => "lock_account";
    public string Description => "Locks an account, so that nobody can sign in with it any more, neither with its password nor with an SSH key. Sessions that are open stay open.";
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new("account", "The name of the account")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var all = await reader.AccountsAsync(cancellation);
        var account = Find(all, arguments["account"]);
        if (account.Id < 0) throw new RejectedException($"{account.Name} is not an account of this server but of its domain, so it can only be locked there.");
        if (account.Id == 0) throw new RejectedException($"{account.Name} has the id 0, and the server needs that one. Switch off its SSH keys instead.");
        if (account.IsExpired) throw new RejectedException($"{account.Name} is locked already.");
        // One that was deleted in the domain leaves only its id behind.
        if (account.IsWayIn && !all.Any(a => a.IsWayIn && a.Name != account.Name && !a.Name.StartsWith("S-1-", StringComparison.Ordinal))) throw new RejectedException($"{account.Name} is the last administrator who can sign in, so nobody could repair this server afterwards.");
        return new ActionPlan($"Lock the account {account.Name}. Nobody can sign in with it any more, and its scheduled jobs do not run. Its files stay, and its programs go on.", async token =>
        {
            await changes.MakeAsync(ChangeKind.LockedAccount, account.Name, $"Account {account.Name} is locked", new() { ["expires"] = account.Expires }, token);
            // Unlocked again, somebody should look at it once more.
            known.Forget(f => f.StartsWith($"account:{account.Name}/", StringComparison.Ordinal));
            return $"{account.Name} is locked. The dashboard can undo that.";
        });
    }

    internal static UserAccount Find(IReadOnlyList<UserAccount> all, string name) => all.FirstOrDefault(a => a.Name == name) ?? throw new RejectedException($"There is no account '{Text.OneLine(name, 60)}'.");
}

public sealed class DisableKeyAction(AccessReader reader, ServerChanges changes, KnownAccess known) : IServerAction
{
    public string Name => "disable_ssh_key";
    public string Description => "Switches off one SSH key of an account. The other keys and the password still work.";
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new("account", "The name of the account"), new("key", "The fingerprint of the key, starting with SHA256:, as the check access showed it")];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var all = reader.Accounts();
        var account = LockAccountAction.Find(all, arguments["account"]);
        var keys = account.Keys.Where(k => k.Fingerprint == arguments["key"]).ToList();
        if (keys.Count == 0) throw new RejectedException($"{account.Name} has no SSH key '{Text.OneLine(arguments["key"], 80)}'.");
        var key = keys[0];
        // A password often does not work over SSH, so only keys count.
        var left = all.Where(a => a.CanSignIn).SelectMany(a => a.Keys.Where(k => a.Name != account.Name || k.Fingerprint != key.Fingerprint).Select(_ => a)).ToList();
        if (left.Count == 0 || (account.AdminBy.Count > 0 && left.All(a => a.AdminBy.Count == 0))) throw new RejectedException("This is the last SSH key with which an administrator can sign in, so nobody could repair this server afterwards.");

        return Task.FromResult(new ActionPlan($"Switch off the SSH key {AccessReader.Describe(key)} of {account.Name}, in {string.Join(" and ", keys.Select(k => k.File).Distinct())}. Whoever has it cannot sign in as {account.Name} with it any more. Sessions that are open stay open.", async token =>
        {
            foreach (var file in keys.Select(k => k.File).Distinct())
                await changes.MakeAsync(ChangeKind.DisabledKey, key.Fingerprint, $"SSH key {AccessReader.Describe(key)} of {account.Name} is off", new() { ["account"] = account.Name, ["file"] = file, ["blob"] = key.Blob }, token);
            if (reader.Accounts().Any(a => a.Name == account.Name && a.Keys.Any(k => k.Fingerprint == key.Fingerprint))) throw new ActionFailedException("The key is still there.");
            known.Forget(f => f == AccessReader.KeyFact(account.Name, key.Fingerprint));
            return "The key is off. The dashboard can undo that.";
        }));
    }
}

public sealed class EndSessionAction(AccessReader reader, IProcessRunner runner) : IServerAction
{
    public string Name => "end_session";
    public string Description => "Ends one login session with everything that runs in it. To keep that person out, first lock the account or switch off the key.";
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new("session", "The id of the session, as the check access showed it")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var session = (await reader.SessionsAsync(cancellation)).FirstOrDefault(s => s.Id == arguments["session"]) ?? throw new RejectedException($"There is no session '{Text.OneLine(arguments["session"], 40)}'.");
        return new ActionPlan($"End the session {session.Id} of {session.User} from {session.From}, since {session.Since}. What runs in it ends too.", async token =>
        {
            var result = await runner.RunAsync("loginctl", ["terminate-session", "--", session.Id], TimeSpan.FromSeconds(30), token);
            if (result.ExitCode != 0) throw new ActionFailedException($"The session could not be ended: {result.Combined}");
            for (var tries = 0; tries < 10; tries++)
            {
                if ((await reader.SessionsAsync(token)).All(s => s.Id != session.Id)) return $"The session of {session.User} has ended.";
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }

            throw new ActionFailedException("The session is still there.");
        });
    }
}

public sealed class ClosePortAction(Settings settings, IAccess reader, ServerChanges changes, KnownAccess known, IFirewall firewall) : IServerAction
{
    /// <summary>The ways to this server for whoever repairs it. systemd holds the port of SSH on some systems. On Windows, TermService is remote desktop.</summary>
    private static readonly string[] Needed = ["sshd", "sshd-session", "dropbear", "systemd", "quibbon", "tailscaled", "TermService"];

    /// <summary>SSH, and the remote management of Windows, whose port belongs to Windows itself.</summary>
    private static readonly int[] NeededPorts = [22, 5985, 5986];

    public string Name => "close_port";
    public string Description => "Closes a TCP port for all other machines in the firewall. The program behind it goes on, and can still be used on this server itself.";
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new("port", "The number of the port, as the check access showed it")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var number = arguments.Number("port", 0, 1, 65535);
        var port = (await reader.PortsAsync(cancellation)).FirstOrDefault(p => p.Port == number) ?? throw new RejectedException($"Port {number} is not open for other machines.");
        if (changes.ClosedPorts.Contains(number)) throw new RejectedException($"Port {number} is closed already.");
        if (port.Container.Length == 0 && (NeededPorts.Contains(number) || number == settings.Port || port.Program.Split([',', ' ', '(', ')']).Any(p => Needed.Contains(p, StringComparer.OrdinalIgnoreCase))))
            throw new RejectedException($"Port {number} belongs to {(port.Program.Length > 0 ? port.Program : "SSH")}, which is needed to reach and repair this server.");
        if (firewall.Problem is { } problem) throw new RejectedException(problem);
        return new ActionPlan($"Close port {number} for all other machines, {AccessReader.Describe(port)}.{(OperatingSystem.IsWindows() ? "" : " Containers cannot use it through this server either.")}", async token =>
        {
            await changes.MakeAsync(ChangeKind.ClosedPort, arguments["port"], $"Port {number} is closed", [], token);
            known.Forget(f => f == $"port:{number}");
            return $"Port {number} is closed. The dashboard can undo that.";
        });
    }
}

public sealed class IsolateContainerAction(Settings settings, DockerClient docker, ServerChanges changes) : IServerAction
{
    private static readonly string[] Endpoint = ["IPAMConfig", "Links", "Aliases", "DriverOpts"];

    public string Name => "isolate_container";
    public string Description => "Takes a container off all its networks, so that nobody reaches it and it reaches nobody. It goes on running, so that a person can look at it later.";
    public bool AlwaysAsks => true;
    public bool IsOffered => settings.Monitor.Services.Exists(s => ServiceNames.IsContainer(s) && !settings.Monitor.IsAddedService(s));
    public IReadOnlyList<Parameter> Parameters => [new("container", "The name of the container")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var name = ServiceNames.Plain(arguments["container"]);
        if (!ServiceNames.IsValid(ServiceNames.OfContainer(name)) || await docker.InspectAsync(name, cancellation) is not { } container || container[nameof(Name)]?.ToString().TrimStart('/') != name)
            throw new RejectedException($"There is no container '{Text.OneLine(name, 80)}'.");
        if (container["State"]?["Running"]?.GetValue<bool>() != true) throw new RejectedException($"{name} does not run.");
        var networks = NetworksOf(container);
        if (networks.ContainsKey("host")) throw new RejectedException($"{name} uses the network of the server itself, so it cannot be taken off it. It can only be stopped.");
        networks.Remove("none");
        if (networks.Count == 0) throw new RejectedException($"{name} is on no network of its own.");
        return new ActionPlan($"Take the container {name} off its networks: {string.Join(", ", networks.Keys)}. Whatever needs it does not work until that is undone. It goes on running.", async token =>
        {
            await changes.MakeAsync(ChangeKind.IsolatedContainer, name, $"Container {name} is off its networks", networks, token);
            return $"{name} is isolated. The dashboard can undo that.";
        });
    }

    /// <summary>With what it takes to join each of them again under the same names.</summary>
    internal static Dictionary<string, string> NetworksOf(JsonNode container) => (container["NetworkSettings"]?["Networks"]?.AsObject() ?? []).ToDictionary(n => n.Key, n =>
        new JsonObject(Endpoint.Select(p => KeyValuePair.Create(p, n.Value?[p]?.DeepClone()))).ToJsonString());
}
