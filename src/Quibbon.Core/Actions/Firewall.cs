using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Actions;

/// <summary>Drops traffic from addresses, and from ranges of them. Both operations can be repeated without harm.</summary>
public interface IFirewall
{
    /// <summary>Why it cannot block anything on this server, for a person, or null.</summary>
    string? Problem { get; }

    /// <exception cref="ActionFailedException">The firewall refused.</exception>
    Task BlockAsync(IPNetwork source, CancellationToken cancellation);

    /// <exception cref="ActionFailedException">The firewall refused.</exception>
    Task UnblockAsync(IPNetwork source, CancellationToken cancellation);
}

/// <summary>A DROP rule in INPUT, for the host, and in Docker's DOCKER-USER chain, for published container ports. Changes no policy.</summary>
/// <param name="hasIptables">For tests.</param>
public sealed class IptablesFirewall(IProcessRunner runner, Func<bool>? hasIptables = null) : IFirewall
{
    public const string Missing = "iptables is not installed on this server, so Quibbon cannot block addresses or close ports. On Debian and Ubuntu, install it with: sudo apt install iptables";

    private static readonly string[] Folders = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin"];

    /// <summary>Asked each time, because a person may install it at any moment.</summary>
    public static bool IsInstalled => Folders.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)).Any(f => File.Exists(Path.Combine(f, "iptables")));

    public string? Problem => hasIptables?.Invoke() ?? IsInstalled ? null : Missing;

    public async Task BlockAsync(IPNetwork source, CancellationToken cancellation)
    {
        foreach (var chain in await ChainsAsync(source, cancellation))
        {
            if ((await RunAsync(source, ["-C", chain, "-s", source.Short(), "-j", "DROP"], cancellation)).ExitCode == 0) continue;
            var result = await RunAsync(source, ["-I", chain, "-s", source.Short(), "-j", "DROP"], cancellation);
            if (result.ExitCode != 0) throw new ActionFailedException($"The firewall refused to block {source.Short()}: {result.Combined}");
        }
    }

    public async Task UnblockAsync(IPNetwork source, CancellationToken cancellation)
    {
        foreach (var chain in await ChainsAsync(source, cancellation))
        {
            if ((await RunAsync(source, ["-C", chain, "-s", source.Short(), "-j", "DROP"], cancellation)).ExitCode != 0) continue;
            var result = await RunAsync(source, ["-D", chain, "-s", source.Short(), "-j", "DROP"], cancellation);
            if (result.ExitCode != 0) throw new ActionFailedException($"The firewall refused to unblock {source.Short()}: {result.Combined}");
        }
    }

    private async Task<IReadOnlyList<string>> ChainsAsync(IPNetwork source, CancellationToken cancellation) =>
        (await RunAsync(source, ["-n", "-L", "DOCKER-USER"], cancellation)).ExitCode == 0 ? ["INPUT", "DOCKER-USER"] : ["INPUT"];

    private Task<ProcessResult> RunAsync(IPNetwork source, IReadOnlyList<string> arguments, CancellationToken cancellation) =>
        runner.RunAsync(source.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? "iptables" : "ip6tables", ["-w", "5", .. arguments], TimeSpan.FromSeconds(20), cancellation);
}

/// <summary>An inbound block rule per address in Windows Firewall, named <c>quibbon-block-…</c>.</summary>
/// <param name="off">For tests: the networks for which it is switched off.</param>
public sealed class WindowsFirewall(IProcessRunner runner, Func<IReadOnlyList<string>>? off = null) : IFirewall
{
    private static readonly (int Id, string Name)[] Networks = [(1, "domain"), (2, "private"), (4, "public")];

    /// <summary>Without it, Windows takes every rule and follows none.</summary>
    public string? Problem => (off ?? SwitchedOff)() is { Count: > 0 } networks
        ? $"Windows Firewall is switched off for {string.Join(" and ", networks)} networks, so Quibbon cannot block addresses or close ports. Switch it on in an administrator PowerShell, after you made sure that it lets in what has to be reachable, such as remote desktop: Set-NetFirewallProfile -All -Enabled True" : null;

    /// <summary>The networks that this server is in now and for which the firewall is off, also when a group policy says so.</summary>
    /// <returns>Empty when that cannot be read.</returns>
    public static IReadOnlyList<string> SwitchedOff()
    {
        if (!OperatingSystem.IsWindows() || Type.GetTypeFromProgID("HNetCfg.FwPolicy2") is not { } type) return [];
        try
        {
            var policy = Activator.CreateInstance(type)!;
            object? Get(string name, params object[] of) => type.InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, policy, of, System.Globalization.CultureInfo.InvariantCulture);
            var now = Convert.ToInt32(Get("CurrentProfileTypes"), System.Globalization.CultureInfo.InvariantCulture);
            return [.. Networks.Where(n => (now & n.Id) != 0 && Get("FirewallEnabled", n.Id) is false).Select(n => n.Name)];
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or System.Reflection.TargetInvocationException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public async Task BlockAsync(IPNetwork source, CancellationToken cancellation)
    {
        await UnblockAsync(source, cancellation);
        var result = await RunAsync(["add", "rule", RuleName(source), "dir=in", "action=block", $"remoteip={source.Short()}", "profile=any"], cancellation);
        if (result.ExitCode != 0) throw new ActionFailedException($"Windows Firewall refused to block {source.Short()}: {result.Combined}");
    }

    public async Task UnblockAsync(IPNetwork source, CancellationToken cancellation)
    {
        if ((await RunAsync(["show", "rule", RuleName(source)], cancellation)).ExitCode != 0) return; // There is no such rule.
        var result = await RunAsync(["delete", "rule", RuleName(source)], cancellation);
        if (result.ExitCode != 0) throw new ActionFailedException($"Windows Firewall refused to unblock {source.Short()}: {result.Combined}");
    }

    private static string RuleName(IPNetwork source) => $"name=quibbon-block-{source.Short()}";

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellation) =>
        runner.RunAsync("netsh", ["advfirewall", "firewall", .. arguments], TimeSpan.FromSeconds(30), cancellation);
}

/// <summary>Addresses that must never be blocked: loopback, private and link-local ranges, this server, and what the operator lists.</summary>
public sealed class NeverBlock
{
    private static readonly string[] BuiltIn =
    [
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.168.0.0/16", "224.0.0.0/3",
        "::/128", "::1/128", "fc00::/7", "fe80::/10", "ff00::/8",
    ];

    private static readonly List<IPNetwork> Private = [.. BuiltIn.Select(IPNetwork.Parse)];

    private readonly List<IPNetwork> _networks;

    /// <summary>Not an address on the internet.</summary>
    public static bool IsPrivate(IPAddress address) => Private.Exists(n => n.Contains(address));

    public NeverBlock(IEnumerable<string> extra) => _networks = BuiltIn.Concat(extra).Select(Parse).ToList();

    public bool Contains(IPAddress address) => For()(address);

    /// <summary>Whether a protected address is in this range.</summary>
    public bool Touches(IPNetwork range) => _networks.Any(n => n.Contains(range.BaseAddress) || range.Contains(n.BaseAddress)) || OwnAddresses().Any(range.Contains);

    /// <summary>The same for many addresses: it asks for this server's own only once, which takes a while.</summary>
    public Func<IPAddress, bool> For()
    {
        var own = OwnAddresses().ToHashSet();
        return address => _networks.Any(n => n.Contains(address)) || own.Contains(address);
    }

    private static IPNetwork Parse(string text)
    {
        if (IPNetwork.TryParse(text, out var network)) return network;
        var address = IPAddress.Parse(text);
        return address.ToNetwork();
    }

    /// <summary>Those of this server.</summary>
    public static IEnumerable<IPAddress> OwnAddresses() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address);
}

public sealed record Block(string Address, DateTimeOffset Until);

public interface IBlocks
{
    Task<IReadOnlyList<Block>> ListAsync(CancellationToken cancellation);

    /// <returns>False when Quibbon did not block this address.</returns>
    Task<bool> UnblockAsync(string address, CancellationToken cancellation);
}

/// <summary>Remembers the blocks in a file, so they end on time and are back after a reboot. Every block ends.</summary>
public sealed class BlockList : IBlocks, IDisposable
{
    private readonly IFirewall _firewall;
    private readonly string _path;
    private readonly AuditLog _audit;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Block> _blocks;

    public BlockList(IFirewall firewall, string path, AuditLog audit, TimeProvider clock)
    {
        (_firewall, _path, _audit, _clock) = (firewall, path, audit, clock);
        _blocks = File.Exists(path) ? (JsonSerializer.Deserialize<List<Block>>(File.ReadAllText(path)) ?? []).ToDictionary(b => b.Address) : [];
    }

    public void Dispose() => _gate.Dispose();

    public IReadOnlyList<Block> Active
    {
        get
        {
            lock (_blocks) return _blocks.Values.OrderBy(b => b.Until).ToList();
        }
    }

    /// <inheritdoc cref="IFirewall.Problem"/>
    public string? Problem => _firewall.Problem;

    public Task<IReadOnlyList<Block>> ListAsync(CancellationToken cancellation) => Task.FromResult(Active);

    /// <param name="address">What <see cref="IPNetworkExtensions.Short"/> gave.</param>
    internal static IPNetwork NetworkOf(string address) => IPNetwork.TryParse(address, out var network) ? network : IPAddress.Parse(address).ToNetwork();

    public Task<Block> BlockAsync(IPAddress address, TimeSpan duration, CancellationToken cancellation) => BlockAsync(address.ToNetwork(), duration, cancellation);

    public async Task<Block> BlockAsync(IPNetwork source, TimeSpan duration, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            // Recorded first: a rule nobody remembers would never end, while a record without a rule does no harm.
            var block = new Block(source.Short(), _clock.GetUtcNow() + duration);
            Block? before;
            lock (_blocks)
            {
                before = _blocks.GetValueOrDefault(block.Address);
                _blocks[block.Address] = block;
            }

            Save();
            try
            {
                await _firewall.BlockAsync(source, cancellation);
            }
            catch (ProcessFailedException e) when (e.NotStarted)
            {
                // Nothing was applied and nothing can be taken back, so it is as before.
                lock (_blocks)
                {
                    if (before is null) _blocks.Remove(block.Address);
                    else _blocks[block.Address] = before;
                }

                Save();
                throw;
            }
            catch
            {
                // Take back whatever part of it was applied. If even that fails, the record stays and the block still ends on time.
                await _firewall.UnblockAsync(source, CancellationToken.None);
                lock (_blocks) _blocks.Remove(block.Address);
                Save();
                throw;
            }

            return block;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> UnblockAsync(string address, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            lock (_blocks)
                if (!_blocks.ContainsKey(address)) return false;
            await _firewall.UnblockAsync(NetworkOf(address), cancellation);
            lock (_blocks) _blocks.Remove(address);
            Save();
            _audit.Write("unblocked", new { address });
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Puts the blocks back after a start, because plain iptables rules do not survive a reboot.</summary>
    public async Task RestoreAsync(CancellationToken cancellation)
    {
        foreach (var block in Active.Where(b => b.Until > _clock.GetUtcNow()))
        {
            try
            {
                await _firewall.BlockAsync(NetworkOf(block.Address), cancellation);
            }
            catch (Exception e) when (e is ActionFailedException or ProcessFailedException)
            {
                _audit.Write("block_restore_failed", new { block.Address, e.Message });
            }
        }
    }

    public async Task RemoveExpiredAsync(CancellationToken cancellation)
    {
        foreach (var block in Active.Where(b => b.Until <= _clock.GetUtcNow()))
        {
            try
            {
                await UnblockAsync(block.Address, cancellation);
            }
            catch (Exception e) when (e is ActionFailedException or ProcessFailedException)
            {
                // Tried again in the next round.
                _audit.Write("unblock_failed", new { block.Address, e.Message });
            }
        }
    }

    private void Save() => AtomicFile.Write(_path, JsonSerializer.Serialize(Active));
}

public sealed class BlockAddressAction(FirewallSettings settings, BlockList blocks, NeverBlock neverBlock) : IServerAction
{
    public const string ActionName = "block_address";

    public string Name => ActionName;
    public string Description => "Blocks one public IP address that attacks or floods this server, for a limited time.";

    public IReadOnlyList<Parameter> Parameters =>
    [
        new("address", "The IPv4 or IPv6 address, exactly as a check showed it"),
        new("hours", $"How long, 1 to {settings.MaxBlockHours} hours (default 24)", Required: false),
    ];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var text = arguments["address"];
        // The strict comparison refuses other spellings of an address, such as 010.1 or 2130706433.
        if (!IPAddress.TryParse(text, out var address) || address.ToString() != text || address.IsIPv4MappedToIPv6 || address.ScopeIdOrZero() != 0)
            throw new RejectedException($"'{Text.OneLine(text, 60)}' is not an IP address.");
        if (neverBlock.Contains(address)) throw new RejectedException($"{address} is protected and is never blocked.");
        if (!context.Evidence.Any(e => Mentions(e, text))) throw new RejectedException($"{address} does not appear in any check of this incident.");

        var hours = arguments.Number("hours", 24, 1, settings.MaxBlockHours);
        if (blocks.Problem is { } problem) throw new RejectedException(problem);
        return Task.FromResult(new ActionPlan($"Block all traffic from {address} in the firewall for {hours} hours.", async token =>
        {
            var block = await blocks.BlockAsync(address, TimeSpan.FromHours(hours), token);
            return $"{address} is blocked until {block.Until:u}.";
        }));
    }

    /// <summary>The whole address, not a part of a longer one: 1.2.3.4 is not mentioned by 11.2.3.45.</summary>
    internal static bool Mentions(string evidence, string address)
    {
        for (var at = evidence.IndexOf(address, StringComparison.Ordinal); at >= 0; at = evidence.IndexOf(address, at + 1, StringComparison.Ordinal))
        {
            var end = at + address.Length;
            if ((at == 0 || !IsPart(evidence[at - 1])) && !ContinuesAt(end)) return true;
        }

        return false;

        // "1.2.3.4: 90 requests" ends the address; "2001:db8::1:2" goes on after 2001:db8::1.
        bool ContinuesAt(int end) => end < evidence.Length && (char.IsAsciiHexDigit(evidence[end]) || (evidence[end] is '.' or ':' && end + 1 < evidence.Length && char.IsAsciiHexDigit(evidence[end + 1])));
        static bool IsPart(char c) => char.IsAsciiHexDigit(c) || c is '.' or ':';
    }
}

/// <summary>Several addresses of one provider often take turns. A range also has innocent people in it, so a person always decides.</summary>
public sealed partial class BlockRangeAction(FirewallSettings settings, BlockList blocks, NeverBlock neverBlock) : IServerAction
{
    public const string ActionName = "block_range";
    private const int Smallest4 = 24, Smallest6 = 64, Needed = 2;

    public string Name => ActionName;
    public string Description => "Blocks a range of up to 256 addresses for a limited time. Only when several addresses of it attack, and then in place of blocking each of them.";
    public bool AlwaysAsks => true;

    public IReadOnlyList<Parameter> Parameters =>
    [
        new("range", "Such as 203.0.113.0/24, at most a /24, or a /64 for IPv6"),
        new("hours", $"How long, 1 to {settings.MaxBlockHours} hours (default 24)", Required: false),
    ];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var text = arguments["range"];
        if (!IPNetwork.TryParse(text, out var range) || range.ToString() != text || range.BaseAddress.IsIPv4MappedToIPv6) throw new RejectedException($"'{Text.OneLine(text, 60)}' is not a range such as 203.0.113.0/24.");
        if (range.PrefixLength < (range.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? Smallest4 : Smallest6)) throw new RejectedException($"{range} is too large. At most a /{Smallest4} can be blocked, and a /{Smallest6} for IPv6.");
        if (neverBlock.Touches(range)) throw new RejectedException($"{range} contains a protected address and is never blocked.");
        if (!context.Evidence.Any(e => BlockAddressAction.Mentions(e, text)) && context.Evidence.SelectMany(e => Word().Matches(e)).Select(m => IPAddress.TryParse(m.Value.TrimEnd('.', ':'), out var a) ? a : null).OfType<IPAddress>().Where(range.Contains).Distinct().Count() < Needed)
            throw new RejectedException($"The checks of this incident do not show {Needed} addresses of {range}.");

        var hours = arguments.Number("hours", 24, 1, settings.MaxBlockHours);
        if (blocks.Problem is { } problem) throw new RejectedException(problem);
        return Task.FromResult(new ActionPlan($"Block all traffic from the range {range} in the firewall for {hours} hours, also from others who use an address of it.", async token =>
        {
            var block = await blocks.BlockAsync(range, TimeSpan.FromHours(hours), token);
            return $"{range} is blocked until {block.Until:u}.";
        }));
    }

    [System.Text.RegularExpressions.GeneratedRegex("[0-9a-fA-F.:]{3,45}")]
    private static partial System.Text.RegularExpressions.Regex Word();
}

internal static class IPNetworkExtensions
{
    public static IPNetwork ToNetwork(this IPAddress address) => new(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);

    /// <summary>A single address without its length.</summary>
    public static string Short(this IPNetwork network) => network.PrefixLength == (network.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128) ? network.BaseAddress.ToString() : network.ToString();
}

internal static class IPAddressExtensions
{
    public static long ScopeIdOrZero(this IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? address.ScopeId : 0;
}
