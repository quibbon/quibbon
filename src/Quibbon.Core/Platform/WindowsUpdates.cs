namespace Quibbon.Platform;

/// <param name="Id">What Windows Update calls it.</param>
public sealed record WindowsUpdate(string Id, string Title);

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
        var answer = await shell.AskAsync(Choose + "@{ updates = @($found | ForEach-Object { @{ id = \"$($_.Identity.UpdateID)\"; title = \"$($_.Title)\" } }) }", TimeSpan.FromMinutes(5), cancellation);
        return WindowsShell.ListOf(answer, "updates").Select(u => new WindowsUpdate(WindowsShell.TextOf(u, "id"), Text.OneLine(WindowsShell.TextOf(u, "title"), 200))).Where(u => u.Id.Length > 0).DistinctBy(u => u.Id).ToList();
    }

    public static string Describe(IEnumerable<WindowsUpdate> updates) => string.Join('\n', updates.Select(u => u.Title));
}
