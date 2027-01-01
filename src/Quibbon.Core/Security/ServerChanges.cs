using System.Text.Json;
using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Security;

public enum ChangeKind
{
    LockedAccount,
    DisabledKey,
    ClosedPort,
    IsolatedContainer,
    UpdatedContainer,

    /// <summary>Nothing changed on the server. A person said that something the hardening test found is intended.</summary>
    AcceptedFinding,
}

/// <summary>Something that Quibbon switched off and can switch on again.</summary>
/// <param name="Data">What the way back needs.</param>
public sealed record ServerChange(string Id, ChangeKind Kind, string Subject, string Title, DateTimeOffset At, Dictionary<string, string> Data);

public interface IChanges
{
    Task<IReadOnlyList<ServerChange>> ListAsync(CancellationToken cancellation);

    /// <returns>False when there is no such change any more.</returns>
    /// <exception cref="ActionFailedException">It did not work, and the change is still there.</exception>
    Task<bool> UndoAsync(string id, string by, CancellationToken cancellation);
}

/// <summary>Makes the changes that keep somebody out, remembers them, and takes them back. Each kind has both directions here, side by side.</summary>
/// <param name="path">The file that remembers them.</param>
/// <param name="onWindows">Which of the two ways to lock accounts and close ports to take.</param>
public sealed class ServerChanges(IProcessRunner runner, FreeRunner freely, DockerClient docker, AuditLog audit, TimeProvider clock, string path, bool onWindows = false) : IChanges, IDisposable
{
    internal const string KeyMark = "#quibbon-disabled ";

    /// <summary>Also finds the marks from before, when Quibbon was called Guardkeep, and mySRE before that.</summary>
    private const string AnyKeyMark = @"^#\(quibbon\|guardkeep\|mysre\)-disabled ";
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(30);

    /// <summary>The old image needs space, and after some time nobody wants to go back to it.</summary>
    public static readonly TimeSpan KeepUpdatesFor = TimeSpan.FromDays(14);

    /// <summary>Nothing happens when the account is gone.</summary>
    private const string SwitchAccount = """
        $wanted = $env:QUIBBON_ON -eq 'yes'
        $account = Get-LocalUser | Where-Object { $_.Name -eq $env:QUIBBON_ACCOUNT } | Select-Object -First 1
        if ($account) { if ($wanted) { $account | Enable-LocalUser } else { $account | Disable-LocalUser } }
        @{ found = [bool]$account; on = [bool]($account -and (Get-LocalUser -SID $account.SID).Enabled) }
        """;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ContainerUpdates _updates = new(docker);
    private volatile IReadOnlyList<ServerChange> _all = File.Exists(path) ? JsonSerializer.Deserialize<List<ServerChange>>(File.ReadAllText(path)) ?? [] : [];

    /// <summary>One was taken back.</summary>
    public event Action? Undone;

    public void Dispose() => _gate.Dispose();

    public IReadOnlyList<ServerChange> All => _all;

    public IEnumerable<int> ClosedPorts => _all.Where(c => c.Kind == ChangeKind.ClosedPort).Select(c => int.Parse(c.Subject, System.Globalization.CultureInfo.InvariantCulture));

    public Task<IReadOnlyList<ServerChange>> ListAsync(CancellationToken cancellation) => Task.FromResult(_all);

    /// <returns>The changes from then on that left a mark with the name of this program in a file or a container.</returns>
    public static IReadOnlyList<ServerChange> MarkedSince(string path, DateTimeOffset since) =>
        !File.Exists(path) ? [] : [.. (JsonSerializer.Deserialize<List<ServerChange>>(File.ReadAllText(path)) ?? []).Where(c => c.At >= since && c.Kind is ChangeKind.DisabledKey or ChangeKind.UpdatedContainer)];

    /// <exception cref="ActionFailedException">It did not work, and nothing is left of it.</exception>
    public async Task MakeAsync(ChangeKind kind, string subject, string title, Dictionary<string, string> data, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            var change = new ServerChange(Guid.NewGuid().ToString("N")[..8], kind, subject, title, clock.GetUtcNow(), data);
            // Remembered first, because nobody would find the way back from a change that nobody knows.
            Save([.. _all, change]);
            try
            {
                await ApplyAsync(change, cancellation);
            }
            catch (ProcessFailedException e) when (e.NotStarted)
            {
                // Each kind first starts what it needs, so nothing was applied, and the way back would fail in the same way.
                Save([.. _all.Where(c => c.Id != change.Id)]);
                throw;
            }
            catch (Exception e) when (e is ActionFailedException or ProcessFailedException or OperationCanceledException)
            {
                await RevertAsync(change, CancellationToken.None);
                Save([.. _all.Where(c => c.Id != change.Id)]);
                throw;
            }

            // How it was before does not matter any more.
            if (kind == ChangeKind.AcceptedFinding) Save([.. _all.Where(c => c.Kind != kind || c.Subject != subject || c.Id == change.Id)]);
            // There is one way back, to the image before this one.
            if (kind == ChangeKind.UpdatedContainer) await ForgetAsync(_all.Where(c => c.Kind == kind && c.Subject == subject && c.Id != change.Id).ToList(), CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> UndoAsync(string id, string by, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            if (_all.FirstOrDefault(c => c.Id == id) is not { } change) return false;
            await RevertAsync(change, cancellation);
            Save([.. _all.Where(c => c.Id != id)]);
            audit.Write("change_undone", new { change.Kind, change.Subject, change.Title, by });
        }
        finally
        {
            _gate.Release();
        }

        Undone?.Invoke();
        return true;
    }

    /// <summary>Ends the way back of updates that are long ago.</summary>
    public async Task ForgetOldAsync(CancellationToken cancellation)
    {
        bool IsOld(ServerChange change) => change.Kind == ChangeKind.UpdatedContainer && clock.GetUtcNow() - change.At > KeepUpdatesFor;
        if (!_all.Any(IsOld)) return;
        await _gate.WaitAsync(cancellation);
        try
        {
            await ForgetAsync(_all.Where(IsOld).ToList(), cancellation);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ForgetAsync(List<ServerChange> changes, CancellationToken cancellation)
    {
        foreach (var change in changes)
        {
            Save([.. _all.Where(c => c.Id != change.Id)]);
            try
            {
                await _updates.ForgetAsync(change.Id, cancellation);
            }
            catch (ProcessFailedException e)
            {
                // The image only needs space.
                audit.Write("old_image_left", new { change.Subject, e.Message });
            }
        }
    }

    /// <summary>When the server went down in the middle of an update, the container may be missing.</summary>
    private async Task FinishUpdatesAsync(CancellationToken cancellation)
    {
        foreach (var change in _all.Where(c => c.Kind == ChangeKind.UpdatedContainer))
        {
            try
            {
                if (!await _updates.IsHalfDoneAsync(change.Subject, change.Id, cancellation)) continue;
                await _updates.PutBackAsync(change.Subject, change.Id, change.Data, cancellation);
                audit.Write("update_put_back", new { change.Subject });
                if (await _updates.IsMadeByAsync(change.Subject, change.Id, cancellation)) continue;
                await _updates.PutBackUpdateAsync(change.Subject, change.Id, change.Data, cancellation);
                Save([.. _all.Where(c => c.Id != change.Id)]);
            }
            catch (ProcessFailedException e)
            {
                audit.Write("change_restore_failed", new { change.Title, e.Message });
            }
        }
    }

    /// <summary>Closes the ports again after a start, because plain iptables rules do not survive a reboot. It also ends what a stop interrupted.</summary>
    public async Task RestoreAsync(CancellationToken cancellation)
    {
        await FinishUpdatesAsync(cancellation);
        foreach (var change in _all.Where(c => c.Kind == ChangeKind.ClosedPort))
        {
            try
            {
                await ApplyAsync(change, cancellation);
            }
            catch (Exception e) when (e is ActionFailedException or ProcessFailedException)
            {
                audit.Write("change_restore_failed", new { change.Title, e.Message });
            }
        }
    }

    private async Task ApplyAsync(ServerChange change, CancellationToken cancellation)
    {
        switch (change.Kind)
        {
            case ChangeKind.LockedAccount when onWindows:
                await SwitchAccountAsync(change.Subject, on: false, cancellation);
                break;
            case ChangeKind.LockedAccount:
                // Locking only the password would leave the SSH keys. An account that has expired lets nobody in.
                Successful(await runner.RunAsync("chage", ["--expiredate", "1", change.Subject], Quick, cancellation));
                break;
            case ChangeKind.DisabledKey:
                // No part of the pattern can hold the separator, a comma: the key is base64, and the rest is fixed.
                await EditKeysAsync(change, $"\\,{AnyKeyMark},!{{\\,{change.Data["blob"]},s,^,{KeyMark},}}", cancellation);
                break;
            case ChangeKind.ClosedPort when onWindows:
                if (!await HasWallRuleAsync(change.Subject, cancellation)) Successful(await WallAsync(["add", "rule", WallRule(change.Subject), "dir=in", "action=block", "protocol=TCP", $"localport={change.Subject}", "profile=any"], cancellation));
                break;
            case ChangeKind.ClosedPort:
                foreach (var (program, rule) in await RulesAsync(change.Subject, cancellation))
                    if ((await IptablesAsync(program, "-C", rule, cancellation)).ExitCode != 0) Successful(await IptablesAsync(program, "-I", rule, cancellation));
                break;
            case ChangeKind.IsolatedContainer:
                foreach (var network in change.Data.Keys) await docker.DisconnectAsync(network, change.Subject, cancellation);
                break;
            case ChangeKind.UpdatedContainer:
                await _updates.UpdateAsync(change.Subject, change.Id, change.Data, cancellation);
                break;
        }
    }

    private async Task RevertAsync(ServerChange change, CancellationToken cancellation)
    {
        switch (change.Kind)
        {
            case ChangeKind.LockedAccount when onWindows:
                await SwitchAccountAsync(change.Subject, on: true, cancellation);
                break;
            case ChangeKind.LockedAccount:
                if (HasAccount(change.Subject)) Successful(await runner.RunAsync("chage", ["--expiredate", change.Data["expires"] is { Length: > 0 } before ? before : "-1", change.Subject], Quick, cancellation));
                break;
            case ChangeKind.DisabledKey:
                if (HasAccount(change.Data["account"]) && File.Exists(change.Data["file"])) await EditKeysAsync(change, $"\\,{change.Data["blob"]},s,{AnyKeyMark},,", cancellation);
                break;
            case ChangeKind.ClosedPort when onWindows:
                if (await HasWallRuleAsync(change.Subject, cancellation)) Successful(await WallAsync(["delete", "rule", WallRule(change.Subject)], cancellation));
                break;
            case ChangeKind.ClosedPort:
                foreach (var (program, rule) in await RulesAsync(change.Subject, cancellation))
                    if ((await IptablesAsync(program, "-C", rule, cancellation)).ExitCode == 0) Successful(await IptablesAsync(program, "-D", rule, cancellation));
                break;
            case ChangeKind.IsolatedContainer:
                if (await docker.InspectAsync(change.Subject, cancellation) is not { } container) break;
                var there = container["NetworkSettings"]?["Networks"]?.AsObject();
                foreach (var (network, endpoint) in change.Data)
                    if (there?.ContainsKey(network) != true) await docker.ConnectAsync(network, change.Subject, JsonNode.Parse(endpoint), cancellation);
                break;
            case ChangeKind.UpdatedContainer:
                if (await _updates.IsMadeByAsync(change.Subject, change.Id, cancellation) && !await _updates.IsHalfDoneAsync(change.Subject, change.Id, cancellation))
                    await _updates.UndoAsync(change.Subject, change.Id, change.Data, cancellation);
                else if (await _updates.IsHalfDoneAsync(change.Subject, change.Id, cancellation) || (await docker.InspectAsync(change.Subject, cancellation))?["Id"]?.ToString() == change.Data["old"])
                    await _updates.PutBackUpdateAsync(change.Subject, change.Id, change.Data, cancellation);
                else
                    throw new ActionFailedException($"Somebody has replaced or removed the container {change.Subject} since that update, so it stays as it is.");
                break;
        }
    }

    /// <summary>As the owner of the file, who can put a link in its place: with the rights of root it could lead to any other file.</summary>
    private async Task EditKeysAsync(ServerChange change, string script, CancellationToken cancellation) =>
        Successful(await freely.RunAsync(change.Data["account"], ["sed", "-i", "-e", script, change.Data["file"]], Quick, cancellation));

    /// <summary>One for the server itself, and one for the ports of containers. Those are sent on before INPUT sees them, and the last
    /// condition tells them from connections that a container makes to the same port somewhere else.</summary>
    private async Task<List<(string Program, string[] Rule)>> RulesAsync(string port, CancellationToken cancellation)
    {
        var rules = new List<(string, string[])>();
        foreach (var program in File.Exists("/proc/net/if_inet6") ? new[] { "iptables", "ip6tables" } : ["iptables"])
        {
            rules.Add((program, ["INPUT", "!", "-i", "lo", "-p", "tcp", "--dport", port, "-j", "DROP"]));
            if ((await runner.RunAsync(program, ["-w", "5", "-n", "-L", "DOCKER-USER"], Quick, cancellation)).ExitCode == 0)
                rules.Add((program, ["DOCKER-USER", "-p", "tcp", "-m", "conntrack", "--ctstate", "DNAT", "--ctorigdstport", port, "-j", "DROP"]));
        }

        return rules;
    }

    private Task<ProcessResult> IptablesAsync(string program, string what, string[] rule, CancellationToken cancellation) => runner.RunAsync(program, ["-w", "5", what, .. rule], Quick, cancellation);

    private async Task SwitchAccountAsync(string name, bool on, CancellationToken cancellation)
    {
        var answer = await new WindowsShell(runner).AskAsync(SwitchAccount, Quick, cancellation, new Dictionary<string, string> { ["QUIBBON_ACCOUNT"] = name, ["QUIBBON_ON"] = on ? "yes" : "no" });
        var found = WindowsShell.TextOf(answer, "found") == "true";
        if (!found && !on) throw new ActionFailedException($"There is no account {name} any more.");
        if (found && WindowsShell.TextOf(answer, "on") == "true" != on) throw new ActionFailedException($"Windows did not change the account {name}.");
    }

    /// <summary>It counts before every rule that lets somebody in. Connections from this server to itself do not pass the firewall.</summary>
    private static string WallRule(string port) => $"name=quibbon-close-{port}";

    private async Task<bool> HasWallRuleAsync(string port, CancellationToken cancellation) => (await WallAsync(["show", "rule", WallRule(port)], cancellation)).ExitCode == 0;

    private Task<ProcessResult> WallAsync(string[] arguments, CancellationToken cancellation) => runner.RunAsync("netsh", ["advfirewall", "firewall", .. arguments], Quick, cancellation);

    private static bool HasAccount(string name) => File.ReadLines("/etc/passwd").Any(l => l.StartsWith($"{name}:", StringComparison.Ordinal));

    private static void Successful(ProcessResult result)
    {
        if (result.ExitCode != 0) throw new ActionFailedException($"That did not work: {Text.OneLine(result.Combined, 500)}");
    }

    private void Save(List<ServerChange> all)
    {
        AtomicFile.Write(path, JsonSerializer.Serialize(all));
        _all = all;
    }
}
