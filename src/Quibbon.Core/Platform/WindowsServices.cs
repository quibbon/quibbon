using System.Runtime.Versioning;
using System.Security;
using System.ServiceProcess;
using Microsoft.Win32;

namespace Quibbon.Platform;

/// <summary>A service that runs on this server.</summary>
/// <param name="Title">What the system calls it in words.</param>
/// <param name="IsOfSystem">It belongs to Windows itself.</param>
public sealed record RunningService(string Name, string Title, bool IsOfSystem = false);

/// <param name="Command">What Windows starts, as the registry has it. Empty if that could not be read.</param>
public sealed record WindowsService(string Name, string Title, bool StartsByItself, string Command);

/// <summary>The services that run on Windows, and which of them matter on a server.</summary>
public static class WindowsServices
{
    /// <summary>Well-known server programs. Many carry a version or the name of an instance, such as <c>MSSQL$SQLEXPRESS</c>.</summary>
    private static readonly string[] Known =
    [
        "W3SVC", "nginx*", "Apache2*", "Apache24*", "caddy", "traefik", "Tomcat*",
        "MSSQLSERVER", "MSSQL$*", "SQLSERVERAGENT", "SQLAgent$*", "SQLBrowser", "MSSQLServerOLAPService", "MSOLAP$*", "MsDtsServer*", "ReportServer*", "SQLServerReportingServices", "PowerBIReportServer",
        "MySQL*", "MariaDB*", "postgresql*", "MongoDB*", "OracleService*", "FirebirdServer*", "Redis*", "Memurai*", "elasticsearch*", "opensearch*", "InfluxDB*",
        "RabbitMQ*", "MSMQ", "docker", "com.docker.service", "vmms", "sshd", "DNS", "DHCPServer", "NTDS", "ADFSSRV", "CertSvc", "MSExchange*", "hMailServer", "FileZilla Server*",
        "Jenkins", "actions.runner.*", "gitlab-runner", "vstsagent.*", "OctopusDeploy*", "Grafana*", "ollama",
    ];

    /// <summary>They run a program of somebody else, so where they are themselves says nothing.</summary>
    private static readonly string[] Hosts = ["nssm.exe", "srvany.exe", "winsw.exe", "dotnet.exe", "java.exe", "node.exe", "python.exe"];

    private static readonly string[] Own = ["quibbon", "quibbon-helper"];

    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    /// <summary>Where installers put programs. What is elsewhere was put there by a person.</summary>
    private static readonly string[] Installed =
        [.. new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData }.Select(Environment.GetFolderPath).Where(f => f.Length > 0)];

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<WindowsService> Running()
    {
        var running = new List<WindowsService>();
        foreach (var controller in ServiceController.GetServices())
            using (controller)
                try
                {
                    // One per signed-in person, with another name each time.
                    if (controller.Status != ServiceControllerStatus.Running || ((int)controller.ServiceType & PerUser) != 0) continue;
                    running.Add(new WindowsService(controller.ServiceName, controller.DisplayName, controller.StartType == ServiceStartMode.Automatic, CommandOf(controller.ServiceName)));
                }
                catch (InvalidOperationException)
                {
                    // It was removed just now, or only the system may read it.
                }

        return running;
    }

    private const int PerUser = 0x40;

    /// <returns>What should be watched, and what else runs.</returns>
    public static (List<string> Chosen, List<RunningService> Others) Choose(IEnumerable<WindowsService> running)
    {
        var (chosen, others) = (new List<string>(), new List<RunningService>());
        foreach (var service in running.Where(s => ServiceNames.IsValid(s.Name) && !Own.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            if (IsKnown(service.Name) || (service.StartsByItself && IsOfPerson(ProgramOf(service.Command)))) chosen.Add(service.Name);
            else others.Add(new RunningService(service.Name, service.Title, ProgramOf(service.Command) is not { Length: > 0 } program || IsIn(program, WindowsFolder)));
        return (chosen, others);
    }

    private static bool IsKnown(string name) =>
        Known.Any(k => k.EndsWith('*') ? name.StartsWith(k[..^1], StringComparison.OrdinalIgnoreCase) : name.Equals(k, StringComparison.OrdinalIgnoreCase));

    private static bool IsOfPerson(string program) =>
        program.Length > 2 && program[1] == ':' && (Hosts.Contains(program[(program.LastIndexOf('\\') + 1)..], StringComparer.OrdinalIgnoreCase) || !Installed.Any(f => IsIn(program, f)));

    private static bool IsIn(string program, string folder) => folder.Length > 0 && program.StartsWith(folder + '\\', StringComparison.OrdinalIgnoreCase);

    /// <summary>The program in a command such as <c>"C:\Program Files\x\x.exe" -s NAME</c>. The quotes are often missing.</summary>
    internal static string ProgramOf(string command)
    {
        var text = command.Trim();
        if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
        if (text.StartsWith('"')) return text[1..].Split('"')[0];
        var end = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return end >= 0 ? text[..(end + 4)] : text.Split(' ')[0];
    }

    [SupportedOSPlatform("windows")]
    private static string CommandOf(string service)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
            return key?.GetValue("ImagePath") as string ?? "";
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
        {
            return "";
        }
    }

    /// <summary>Where the instances of SQL Server on this computer put their backups, unless somebody says otherwise.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<string> SqlBackupFolders()
    {
        const string Root = @"SOFTWARE\Microsoft\Microsoft SQL Server";
        try
        {
            using var names = Registry.LocalMachine.OpenSubKey($@"{Root}\Instance Names\SQL");
            var folders = new List<string>();
            foreach (var instance in names?.GetValueNames() ?? [])
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"{Root}\{names!.GetValue(instance)}\MSSQLServer");
                // A folder on another computer is not for this server to watch.
                if (key?.GetValue("BackupDirectory") is string { Length: > 2 } folder && folder[1] == ':') folders.Add(folder);
            }

            return folders;
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }
}
