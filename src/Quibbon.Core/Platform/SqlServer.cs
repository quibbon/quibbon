using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Quibbon.Platform;

/// <summary>Asks an instance of SQL Server on this computer. It needs no driver, because Windows PowerShell brings one, and no password, because Windows says who asks.</summary>
public sealed class SqlServer(WindowsShell shell)
{
    public const string Default = "MSSQLSERVER", Account = @"NT AUTHORITY\SYSTEM";

    /// <summary>The login is refused, the database cannot be opened, or a right is missing.</summary>
    private static readonly int[] Refusals = [229, 230, 262, 297, 300, 371, 916, 4060, 18452, 18456];

    /// <summary>Each part stands alone, so that one that is refused does not hide the others. The queries are text of Quibbon too, and go the same way as values.</summary>
    private const string Script = """
        $result = @{ login = 0; parts = @{}; refused = @{} }
        $connection = New-Object Data.SqlClient.SqlConnection "Server=$env:QUIBBON_SQL_SERVER;Integrated Security=true;Connect Timeout=10;Application Name=Quibbon;Pooling=false"
        try { $connection.Open() } catch { $e = $_.Exception; while ($e.InnerException -and $e -isnot [Data.SqlClient.SqlException]) { $e = $e.InnerException }; if ($e -is [Data.SqlClient.SqlException] -and $e.Number -gt 200) { $result.login = $e.Number; return $result }; throw $e }
        try {
            foreach ($part in Get-ChildItem env:QUIBBON_SQL_PART_*) {
                $name = $part.Name.Substring(17).ToLowerInvariant()
                $command = $connection.CreateCommand(); $command.CommandText = "set nocount on; set lock_timeout 5000; set transaction isolation level read uncommitted; $($part.Value)"; $command.CommandTimeout = 30
                try {
                    $reader = $command.ExecuteReader(); $rows = @()
                    try { while ($reader.Read()) { $row = [ordered]@{}; for ($i = 0; $i -lt $reader.FieldCount; $i++) { $row[$reader.GetName($i)] = $(if ($reader.IsDBNull($i)) { $null } else { "$($reader.GetValue($i))" }) }; $rows += $row } } finally { $reader.Dispose() }
                    $result.parts[$name] = @($rows)
                } catch { $e = $_.Exception; while ($e.InnerException -and $e -isnot [Data.SqlClient.SqlException]) { $e = $e.InnerException }; $result.refused[$name] = @{ number = $e.Number; why = "$($e.Message)" } }
            }
        } finally { $connection.Dispose() }
        $result
        """;

    /// <summary>What an administrator of the database runs once. Everything in it is only for reading.</summary>
    public const string Grant = """
        USE master; IF SUSER_ID('NT AUTHORITY\SYSTEM') IS NULL CREATE LOGIN [NT AUTHORITY\SYSTEM] FROM WINDOWS; GRANT VIEW SERVER STATE TO [NT AUTHORITY\SYSTEM]; GRANT VIEW ANY DEFINITION TO [NT AUTHORITY\SYSTEM]; USE msdb; IF USER_ID('NT AUTHORITY\SYSTEM') IS NULL CREATE USER [NT AUTHORITY\SYSTEM]; ALTER ROLE db_datareader ADD MEMBER [NT AUTHORITY\SYSTEM];
        """;

    /// <summary>The instances that are installed here.</summary>
    public static IReadOnlyList<string> Instances()
    {
        if (!OperatingSystem.IsWindows()) return [];
        using var names = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL");
        return [.. (names?.GetValueNames() ?? []).Order(StringComparer.OrdinalIgnoreCase)];
    }

    public static string TitleOf(string instance) => instance == Default ? "SQL Server" : $"SQL Server {instance}";

    public static string ServiceOf(string instance) => instance == Default ? Default : $"MSSQL${instance}";

    /// <param name="queries">By a name for each of them.</param>
    /// <exception cref="ProcessFailedException">It does not answer.</exception>
    public async Task<SqlAnswer> AskAsync(string instance, IReadOnlyDictionary<string, string> queries, CancellationToken cancellation)
    {
        var values = queries.ToDictionary(q => $"QUIBBON_SQL_PART_{q.Key}", q => q.Value);
        values["QUIBBON_SQL_SERVER"] = instance == Default ? "." : instance.Contains('\\', StringComparison.Ordinal) ? instance : $".\\{instance}";
        var answer = await shell.AskAsync(Script, TimeSpan.FromMinutes(2), cancellation, values);
        var login = (int)WindowsShell.NumberOf(answer, "login");
        if (login != 0) return Refusals.Contains(login) ? new SqlAnswer(new Dictionary<string, IReadOnlyList<JsonNode>>(), [.. queries.Keys], []) : throw new ProcessFailedException($"{TitleOf(instance)} does not let anybody in now (error {login}).");
        var refused = (answer["refused"] as JsonObject ?? []).Select(r => (Name: r.Key, Number: (int)WindowsShell.NumberOf(r.Value, "number"), Why: Text.OneLine(WindowsShell.TextOf(r.Value, "why"), 200))).ToList();
        return new SqlAnswer((answer["parts"] as JsonObject ?? []).ToDictionary(p => p.Key, p => (IReadOnlyList<JsonNode>)[.. WindowsShell.ListOf(answer["parts"], p.Key)]),
            [.. refused.Where(r => Refusals.Contains(r.Number)).Select(r => r.Name)], [.. refused.Where(r => !Refusals.Contains(r.Number)).Select(r => $"{r.Name}: {r.Why}")]);
    }
}

/// <param name="Parts">The rows of each query that worked.</param>
/// <param name="NotAllowed">The names of those for which a right is missing.</param>
/// <param name="Failed">What went wrong with the others.</param>
public sealed record SqlAnswer(IReadOnlyDictionary<string, IReadOnlyList<JsonNode>> Parts, IReadOnlyList<string> NotAllowed, IReadOnlyList<string> Failed)
{
    public IReadOnlyList<JsonNode> Of(string part) => Parts.GetValueOrDefault(part, []);

    public bool Has(string part) => Parts.ContainsKey(part);
}
