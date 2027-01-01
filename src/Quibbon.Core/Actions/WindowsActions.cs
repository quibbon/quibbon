using System.Xml.Linq;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Watches;

namespace Quibbon.Actions;

/// <summary>The same as <see cref="InstallSecurityUpdatesAction"/>, with Windows Update. It installs exactly the updates that a person saw, and never reboots.</summary>
public sealed class InstallWindowsUpdatesAction(WindowsUpdates updates) : IServerAction
{
    public string Name => InstallSecurityUpdatesAction.ActionName;
    public string Description => "Installs the security updates of Windows that wait, and no others. Programs that they belong to, such as SQL Server, restart. Windows itself does not reboot.";
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var all = await updates.WaitingAsync(cancellation);
        if (all.Count == 0) throw new RejectedException("No security updates are waiting.");
        var (ready, others) = (all.Where(u => !u.NeedsPerson).ToList(), all.Where(u => u.NeedsPerson).ToList());
        var left = others.Count == 0 ? "" : $"\nThese ask something or have terms of their own, so a person has to install them in the settings of Windows:\n{WindowsUpdates.Describe(others)}";
        if (ready.Count == 0) throw new RejectedException($"Nothing can be installed from here.{left}");
        return new ActionPlan($"Install {ready.Count} security updates of Windows. Programs that they belong to, such as SQL Server, restart. Windows does not reboot, also if an update needs that.\n{WindowsUpdates.Describe(ready)}{left}", async token =>
        {
            var (installed, needsReboot, problems) = await updates.InstallAsync(ready, token);
            var reboot = needsReboot ? " The server needs a reboot for some of them." : "";
            return problems.Count > 0 ? throw new ActionFailedException($"{installed} of {ready.Count} security updates are installed.{reboot} {Text.Truncate(string.Join(' ', problems), 1000)}") : $"{installed} of {ready.Count} security updates are installed.{reboot}";
        });
    }
}

/// <summary>The same as <see cref="RestartFailedUnitAction"/>, for services and scheduled tasks of Windows.</summary>
public sealed class StartFailedOnWindowsAction(WindowsFailures failures, WindowsShell shell, IServiceManager services) : IServerAction
{
    /// <summary>Most tasks that fail do so within seconds. Nobody should wait here for one that takes hours.</summary>
    private const string TaskScript = """
        $path = $env:QUIBBON_TASK; $cut = $path.LastIndexOf('\') + 1
        $task = Get-ScheduledTask -TaskPath $path.Substring(0, $cut) | Where-Object { $_.TaskName -eq $path.Substring($cut) } | Select-Object -First 1
        if (-not $task) { throw 'There is no such task any more.' }
        $before = ($task | Get-ScheduledTaskInfo).LastRunTime
        $task | Start-ScheduledTask
        $end = (Get-Date).AddSeconds(60); $started = $false
        do {
            Start-Sleep -Milliseconds 500
            $running = "$(($task | Get-ScheduledTask).State)" -eq 'Running'; $info = $task | Get-ScheduledTaskInfo
            if ($running -or $info.LastRunTime -ne $before) { $started = $true }
        } while ((Get-Date) -lt $end -and ($running -or -not $started))
        @{ started = $started; running = $running; code = [int64]$info.LastTaskResult }
        """;

    /// <summary>What a task has while it runs.</summary>
    private const uint StillRuns = 0x41301;

    public string Name => "restart_failed_unit";
    public string Description => "Starts a service or scheduled task of Windows again that is reported as failed.";
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("unit", @"The failed service, or task: and the path of a scheduled task, such as task:\Backup")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var name = (await WindowsFailedProbe.RequireFailedAsync(failures, arguments["unit"], cancellation)).Name;
        if (!name.StartsWith(WindowsFailures.Task, StringComparison.Ordinal))
            return new ActionPlan($"Start the failed service {name} again.", async token =>
            {
                await services.RestartAsync(name, token);
                // Many end again at once.
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                return await services.GetStateAsync(name, token) == ServiceState.Running ? $"{name} was started and is running." : throw new ActionFailedException($"{name} was started but ended again.");
            });

        var path = name[WindowsFailures.Task.Length..];
        return new ActionPlan($"Run the failed scheduled task {path} again, now.", async token =>
        {
            var result = await shell.AskAsync(TaskScript, TimeSpan.FromSeconds(100), token, new Dictionary<string, string> { ["QUIBBON_TASK"] = path });
            var code = (uint)WindowsShell.NumberOf(result, "code");
            if (WindowsShell.TextOf(result, "started") != "true") throw new ActionFailedException($"Windows did not start the task {path}. Its conditions may not be met.");
            if (WindowsShell.TextOf(result, "running") == "true" || code == StillRuns) return $"{path} was started and still runs after a minute. Quibbon tells you if it fails again.";
            return code == 0 ? $"{path} was started and is done." : throw new ActionFailedException($"{path} failed again, with code {code} (0x{code:X}).");
        });
    }
}

/// <summary>Starts an application pool of IIS, or has it begin with a new process.</summary>
/// <param name="load">For tests: the settings of IIS.</param>
public sealed class RestartAppPoolAction(IProcessRunner runner, Func<XDocument>? load = null) : IServerAction
{
    public const string ActionName = "restart_app_pool";

    public string Name => ActionName;
    public string Description => "Starts an application pool of IIS that has stopped. One that runs gets a new process, for example when it hangs or uses too much memory; requests go on, but what it kept only in memory, such as logins, is lost.";
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("pool", "The name of the application pool, as the check iis showed it")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        IReadOnlySet<string> wanted;
        try
        {
            wanted = Iis.Pools((load ?? Iis.Load)());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RejectedException($"The settings of IIS cannot be read: {e.Message}");
        }

        var states = await Iis.StatesAsync(runner, "apppool", cancellation);
        // The name as IIS has it goes on, and not what somebody typed.
        var name = states.Keys.FirstOrDefault(n => n.Equals(arguments["pool"], StringComparison.OrdinalIgnoreCase)) ?? throw new RejectedException($"IIS has no application pool '{Text.OneLine(arguments["pool"], 80)}'.");
        if (!wanted.Contains(name)) throw new RejectedException($"Somebody switched off the application pool {name} on purpose, or no website uses it.");
        var runs = states[name] == "Started";
        if (!runs && states[name] != "Stopped") throw new RejectedException($"The application pool {name} is just starting or stopping. Try again in a moment.");
        return new ActionPlan(runs ? $"Give the application pool {name} of IIS a new process. What its websites kept only in memory, such as logins, is lost." : $"Start the application pool {name} of IIS, which has stopped.", async token =>
        {
            var result = await runner.RunAsync(Iis.Program, [runs ? "recycle" : "start", "apppool", $"/apppool.name:{name}"], TimeSpan.FromMinutes(2), token);
            if (result.ExitCode != 0) throw new ActionFailedException($"IIS refused: {Text.OneLine(result.Combined, 500)}");
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            return (await Iis.StatesAsync(runner, "apppool", token)).GetValueOrDefault(name) == "Started" ? $"The application pool {name} {(runs ? "has a new process" : "runs")}." : throw new ActionFailedException($"The application pool {name} has stopped again.");
        });
    }
}
