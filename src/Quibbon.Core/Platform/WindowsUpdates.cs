namespace Quibbon.Platform;

/// <param name="Id">What Windows Update calls it.</param>
/// <param name="NeedsPerson">It has terms that nobody has accepted yet, or asks something while it installs.</param>
public sealed record WindowsUpdate(string Id, string Title, bool NeedsPerson = false);

/// <summary>Security updates of Windows and of what Windows Update takes care of, such as SQL Server.</summary>
public sealed class WindowsUpdates(WindowsShell shell)
{
    /// <summary>Security updates, critical updates and the monthly rollups. New signatures for Defender come several times a day and install themselves.</summary>
    internal const string Choose = """
        $wanted = '0fa1201d-4330-4fa8-8ae9-b877473b6441', 'e6cf1350-c01b-414d-a61f-263d14d133b4', '28bc880e-0592-4cbf-8f95-c79b17911d5f'
        $session = New-Object -ComObject Microsoft.Update.Session
        $found = @($session.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0 and Type='Software'").Updates | Where-Object {
            $kinds = @($_.Categories | ForEach-Object { "$($_.CategoryID)".ToLowerInvariant() })
            $kinds -notcontains 'e0789628-ce08-4437-be74-2495b842f43b' -and ($_.MsrcSeverity -or @($kinds | Where-Object { $wanted -contains $_ }).Count -gt 0) })

        """;

    /// <exception cref="ProcessFailedException">Windows Update does not answer.</exception>
    public async Task<IReadOnlyList<WindowsUpdate>> WaitingAsync(CancellationToken cancellation)
    {
        var answer = await shell.AskAsync(Choose + "@{ updates = @($found | ForEach-Object { @{ id = \"$($_.Identity.UpdateID)\"; title = \"$($_.Title)\"; person = -not $_.EulaAccepted -or [bool]$_.InstallationBehavior.CanRequestUserInput } }) }", TimeSpan.FromMinutes(5), cancellation);
        return WindowsShell.ListOf(answer, "updates").Select(u => new WindowsUpdate(WindowsShell.TextOf(u, "id"), Text.OneLine(WindowsShell.TextOf(u, "title"), 200), WindowsShell.TextOf(u, "person") == "true")).Where(u => u.Id.Length > 0).DistinctBy(u => u.Id).OrderBy(u => u.Title, StringComparer.Ordinal).ThenBy(u => u.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>The result of each: 2 is done, and 3 is done with a warning.</summary>
    private const string Install = """
        $ids = "$env:QUIBBON_UPDATES".Split(',')
        $chosen = New-Object -ComObject Microsoft.Update.UpdateColl
        foreach ($update in $found) { if ($ids -contains "$($update.Identity.UpdateID)") { [void]$chosen.Add($update) } }
        if ($chosen.Count -eq 0) { return @{ installed = 0; reboot = $false; problems = @('Windows Update does not offer them any more.') } }
        $installer = $session.CreateUpdateInstaller()
        if ($installer.IsBusy) { throw 'Windows is installing something else now. Try again later.' }
        if ($installer.RebootRequiredBeforeInstallation) { throw 'The server needs a reboot before it can install anything more.' }
        $downloader = $session.CreateUpdateDownloader(); $downloader.Updates = $chosen; [void]$downloader.Download()
        $ready = New-Object -ComObject Microsoft.Update.UpdateColl; $problems = @()
        foreach ($update in $chosen) { if ($update.IsDownloaded) { [void]$ready.Add($update) } else { $problems += "$($update.Title) could not be downloaded." } }
        $done = 0; $reboot = $false
        if ($ready.Count -gt 0) {
            $installer.Updates = $ready; $result = $installer.Install(); $reboot = [bool]$result.RebootRequired
            for ($i = 0; $i -lt $ready.Count; $i++) { $one = $result.GetUpdateResult($i); if (2, 3 -contains [int]$one.ResultCode) { $done++ } else { $problems += ('{0} failed with code 0x{1:X8}.' -f $ready.Item($i).Title, $one.HResult) } }
        }
        @{ installed = $done; reboot = $reboot; problems = @($problems) }
        """;

    /// <summary>Downloads and installs these, and only these. Windows does not reboot.</summary>
    /// <exception cref="ProcessFailedException">Nothing was installed, or it took too long.</exception>
    public async Task<(long Installed, bool NeedsReboot, IReadOnlyList<string> Problems)> InstallAsync(IReadOnlyList<WindowsUpdate> chosen, CancellationToken cancellation)
    {
        var answer = await shell.AskAsync(Choose + Install, TimeSpan.FromMinutes(40), cancellation, new Dictionary<string, string> { ["QUIBBON_UPDATES"] = string.Join(',', chosen.Select(u => u.Id)) });
        return (WindowsShell.NumberOf(answer, "installed"), WindowsShell.TextOf(answer, "reboot") == "true", [.. WindowsShell.ListOf(answer, "problems").Select(p => Text.OneLine(p.ToString(), 300))]);
    }

    public static string Describe(IEnumerable<WindowsUpdate> updates) => string.Join('\n', updates.Select(u => u.Title));
}
