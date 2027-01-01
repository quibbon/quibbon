using System.Globalization;
using System.Text;
using Quibbon.Platform;
using Quibbon.Watches;
using static Quibbon.Platform.WindowsShell;

namespace Quibbon.Probes;

/// <summary>What the event logs of Windows say about one service.</summary>
public static class WindowsEvents
{
    /// <summary>Its own messages, those of the service manager about it, and crashes of its program.</summary>
    private const string Script = """
        $name = $env:QUIBBON_SERVICE; $since = (Get-Date).AddDays(-7)
        $title = ''; $exe = ''
        $service = Get-CimInstance Win32_Service | Where-Object { $_.Name -eq $name } | Select-Object -First 1
        if ($service) { $title = "$($service.DisplayName)"; if ("$($service.PathName)" -match '([^\\"]+\.exe)') { $exe = $Matches[1] } }
        function Find($filter) { try { @(Get-WinEvent -FilterHashtable $filter -MaxEvents 300 -ErrorAction Stop) } catch { @() } }
        $manager = Find @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $since } | Where-Object { $values = @($_.Properties | ForEach-Object { "$($_.Value)" }); $values -contains $name -or ($title -and $values -contains $title) }
        $own = Find @{ LogName = 'Application'; ProviderName = $name; StartTime = $since }
        $crashes = @(); if ($exe -and $exe -ne 'svchost.exe') { $crashes = @(foreach ($p in 'Application Error', '.NET Runtime') { Find @{ LogName = 'Application'; ProviderName = $p; StartTime = $since } }) | Where-Object { "$($_.Message)".IndexOf($exe, [StringComparison]::OrdinalIgnoreCase) -ge 0 } }
        @{ events = @(@($manager) + @($own) + @($crashes) | Where-Object { $_ } | Sort-Object TimeCreated -Descending | Select-Object -First 40 | ForEach-Object { @{ at = $_.TimeCreated.ToString('yyyy-MM-dd HH:mm:ss'); level = [int]$_.Level; from = $_.ProviderName; text = "$($_.Message)" } }) }
        """;

    /// <returns>The latest ones last, as in a log.</returns>
    public static async Task<string> OfServiceAsync(WindowsShell shell, string service, CancellationToken cancellation)
    {
        try
        {
            var events = ListOf(await shell.AskAsync(Script, TimeSpan.FromSeconds(45), cancellation, new Dictionary<string, string> { ["QUIBBON_SERVICE"] = service }), "events").Reverse().ToList();
            var text = new StringBuilder("Event log of the last 7 days:\n");
            if (events.Count == 0) text.Append("nothing about this service");
            foreach (var e in events) text.AppendLine(CultureInfo.InvariantCulture, $"{TextOf(e, "at")} {NumberOf(e, "level") switch { 1 or 2 => "ERROR", 3 => "warning", _ => "info" }} {TextOf(e, "from")}: {Text.OneLine(TextOf(e, "text"), 500)}");
            return text.ToString().TrimEnd();
        }
        catch (ProcessFailedException e)
        {
            return $"The event log cannot be read. {e.Message}";
        }
    }
}

/// <summary>The same as <see cref="FailedUnitProbe"/>, for Windows.</summary>
public sealed class WindowsFailedProbe(WindowsFailures failures, WindowsShell shell) : IProbe
{
    private const string TaskScript = """
        $path = $env:QUIBBON_TASK; $cut = $path.LastIndexOf('\') + 1
        $task = Get-ScheduledTask -TaskPath $path.Substring(0, $cut) | Where-Object { $_.TaskName -eq $path.Substring($cut) } | Select-Object -First 1
        $info = $task | Get-ScheduledTaskInfo
        @{ account = "$($task.Principal.UserId)"; next = "$($info.NextRunTime)"; missed = $info.NumberOfMissedRuns; runs = @($task.Actions | ForEach-Object { "$($_.Execute)" }) }
        """;

    public string Name => "failed_unit";
    public string Description => "Why a service or scheduled task that is reported as failed did not work, with the latest messages about it.";
    public IReadOnlyList<Parameter> Parameters => [new("unit", @"The failed service, or task: and the path of a scheduled task, such as task:\Backup")];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var failed = await RequireFailedAsync(failures, arguments["unit"], cancellation);
        if (!failed.Name.StartsWith(WindowsFailures.Task, StringComparison.Ordinal)) return $"{failed.Why}\n\n{await WindowsEvents.OfServiceAsync(shell, failed.Name, cancellation)}";
        var task = await shell.AskAsync(TaskScript, TimeSpan.FromSeconds(30), cancellation, new Dictionary<string, string> { ["QUIBBON_TASK"] = failed.Name[WindowsFailures.Task.Length..] });
        // Its arguments may hold a password.
        return $"{failed.Why}\nIt runs as {TextOf(task, "account")}: {string.Join(", ", ListOf(task, "runs"))}\nNext run: {(TextOf(task, "next") is { Length: > 0 } next ? next : "none")}. Missed runs: {NumberOf(task, "missed")}.";
    }

    /// <exception cref="RejectedException">It is not failed now.</exception>
    public static async Task<FailedOnWindows> RequireFailedAsync(WindowsFailures failures, string name, CancellationToken cancellation)
    {
        var failed = await failures.ListAsync(cancellation);
        return failed.FirstOrDefault(f => f.Name == name) ?? throw new RejectedException($"'{Text.OneLine(name, 80)}' is not among what failed: {(failed.Count == 0 ? "there is nothing" : string.Join(", ", failed.Select(f => f.Name)))}.");
    }
}
