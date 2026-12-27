using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Guardkeep.Incidents;
using Guardkeep.Platform;

namespace Guardkeep.Actions;

/// <summary>Drops traffic from single addresses. Both operations can be repeated without harm.</summary>
public interface IFirewall
{
    /// <summary>Why it cannot block anything on this server, for a person, or null.</summary>
    string? Problem { get; }

    /// <exception cref="ActionFailedException">The firewall refused.</exception>
    Task BlockAsync(IPAddress address, CancellationToken cancellation);

    /// <exception cref="ActionFailedException">The firewall refused.</exception>
    Task UnblockAsync(IPAddress address, CancellationToken cancellation);
}

/// <summary>A DROP rule in INPUT, for the host, and in Docker's DOCKER-USER chain, for published container ports. Changes no policy.</summary>
/// <param name="hasIptables">For tests.</param>
public sealed class IptablesFirewall(IProcessRunner runner, Func<bool>? hasIptables = null) : IFirewall
{
    public const string Missing = "iptables is not installed on this server, so Guardkeep cannot block addresses or close ports. On Debian and Ubuntu, install it with: sudo apt install iptables";

    private static readonly string[] Folders = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin"];

    /// <summary>Asked each time, because a person may install it at any moment.</summary>
    public static bool IsInstalled => Folders.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)).Any(f => File.Exists(Path.Combine(f, "iptables")));

    public string? Problem => hasIptables?.Invoke() ?? IsInstalled ? null : Missing;

    public async Task BlockAsync(IPAddress address, CancellationToken cancellation)
    {
        foreach (var chain in await ChainsAsync(address, cancellation))
        {
            if ((await RunAsync(address, ["-C", chain, "-s", address.ToString(), "-j", "DROP"], cancellation)).ExitCode == 0) continue;
            var result = await RunAsync(address, ["-I", chain, "-s", address.ToString(), "-j", "DROP"], cancellation);
            if (result.ExitCode != 0) throw new ActionFailedException($"The firewall refused to block {address}: {result.Combined}");
        }
    }

    public async Task UnblockAsync(IPAddress address, CancellationToken cancellation)
    {
        foreach (var chain in await ChainsAsync(address, cancellation))
        {
            if ((await RunAsync(address, ["-C", chain, "-s", address.ToString(), "-j", "DROP"], cancellation)).ExitCode != 0) continue;
            var result = await RunAsync(address, ["-D", chain, "-s", address.ToString(), "-j", "DROP"], cancellation);
            if (result.ExitCode != 0) throw new ActionFailedException($"The firewall refused to unblock {address}: {result.Combined}");
        }
    }

    private async Task<IReadOnlyList<string>> ChainsAsync(IPAddress address, CancellationToken cancellation) =>
        (await RunAsync(address, ["-n", "-L", "DOCKER-USER"], cancellation)).ExitCode == 0 ? ["INPUT", "DOCKER-USER"] : ["INPUT"];

    private Task<ProcessResult> RunAsync(IPAddress address, IReadOnlyList<string> arguments, CancellationToken cancellation) =>
        runner.RunAsync(address.AddressFamily == AddressFamily.InterNetwork ? "iptables" : "ip6tables", ["-w", "5", .. arguments], TimeSpan.FromSeconds(20), cancellation);
}

/// <summary>An inbound block rule per address in Windows Firewall, named <c>guardkeep-block-…</c>.</summary>
public sealed class WindowsFirewall(IProcessRunner runner) : IFirewall
{
    public string? Problem => null;

    public async Task BlockAsync(IPAddress address, CancellationToken cancellation)
    {
        await UnblockAsync(address, cancellation);
        var result = await RunAsync(["add", "rule", RuleName(address), "dir=in", "action=block", $"remoteip={address}", "profile=any"], cancellation);
        if (result.ExitCode != 0) throw new ActionFailedException($"Windows Firewall refused to block {address}: {result.Combined}");
    }

    public async Task UnblockAsync(IPAddress address, CancellationToken cancellation)
    {
        if ((await RunAsync(["show", "rule", RuleName(address)], cancellation)).ExitCode != 0) return; // There is no such rule.
        var result = await RunAsync(["delete", "rule", RuleName(address)], cancellation);
        if (result.ExitCode != 0) throw new ActionFailedException($"Windows Firewall refused to unblock {address}: {result.Combined}");
    }

    private static string RuleName(IPAddress address) => $"name=guardkeep-block-{address}";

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

    private readonly List<IPNetwork> _networks;

    public NeverBlock(IEnumerable<string> extra) => _networks = BuiltIn.Concat(extra).Select(Parse).ToList();

    public bool Contains(IPAddress address) => For()(address);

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
        return new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
    }

    private static IEnumerable<IPAddress> OwnAddresses() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address);
}

public sealed record Block(string Address, DateTimeOffset Until);

public interface IBlocks
{
    Task<IReadOnlyList<Block>> ListAsync(CancellationToken cancellation);

    /// <returns>False when Guardkeep did not block this address.</returns>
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

    public async Task<Block> BlockAsync(IPAddress address, TimeSpan duration, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            // Recorded first: a rule nobody remembers would never end, while a record without a rule does no harm.
            var block = new Block(address.ToString(), _clock.GetUtcNow() + duration);
            Block? before;
            lock (_blocks)
            {
                before = _blocks.GetValueOrDefault(block.Address);
                _blocks[block.Address] = block;
            }

            Save();
            try
            {
                await _firewall.BlockAsync(address, cancellation);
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
                await _firewall.UnblockAsync(address, CancellationToken.None);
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
            await _firewall.UnblockAsync(IPAddress.Parse(address), cancellation);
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
                await _firewall.BlockAsync(IPAddress.Parse(block.Address), cancellation);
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

internal static class IPAddressExtensions
{
    public static long ScopeIdOrZero(this IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? address.ScopeId : 0;
}
