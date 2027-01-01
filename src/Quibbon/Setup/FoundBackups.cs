using System.Globalization;
using Quibbon.Platform;

namespace Quibbon.Setup;

/// <summary>Looks in the usual places for folders in which something leaves backups. It reads names, sizes and dates.</summary>
internal static class FoundBackups
{
    private const int MostFolders = 20, MostFiles = 5000;
    private static readonly string[] Roots = ["/backup", "/backups", "/var/backups", "/srv/backup", "/srv/backups", "/opt/backup", "/opt/backups", "/root/backup", "/root/backups"];
    private static readonly string[] Endings = [".dump", ".sql", ".gz", ".tgz", ".zst", ".xz", ".bz2", ".7z", ".zip", ".tar", ".bak", ".age", ".gpg", ".archive", ".rdb"];
    private static readonly EnumerationOptions Quietly = new() { IgnoreInaccessible = true };

    public static IReadOnlyList<FoundBackup> Look(DateTime now)
    {
        if (OperatingSystem.IsWindows()) return Look([.. DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).SelectMany(d => new[] { $"{d.Name}Backup", $"{d.Name}Backups" }), .. WindowsServices.SqlBackupFolders()], now);
        var homes = Directory.Exists("/home") ? Directory.GetDirectories("/home", "*", Quietly).SelectMany(h => new[] { $"{h}/backup", $"{h}/backups" }) : [];
        return Look([.. Roots, .. homes], now);
    }

    internal static IReadOnlyList<FoundBackup> Look(IEnumerable<string> roots, DateTime now)
    {
        var found = new List<FoundBackup>();
        // Debian keeps copies of its own lists directly in /var/backups.
        var folders = roots.Where(r => Directory.Exists(r) && !IsLink(r)).SelectMany(r => (r == "/var/backups" ? [] : new[] { r }).Concat(Directory.GetDirectories(r, "*", Quietly).Where(f => !IsLink(f)).Order(StringComparer.Ordinal)));
        foreach (var folder in folders)
        {
            if (found.Count == MostFolders) break;
            var files = new DirectoryInfo(folder).EnumerateFiles("*", Quietly).Take(MostFiles).Where(f => Endings.Contains(f.Extension.ToLowerInvariant())).ToList();
            if (files.Count == 0) continue;
            var newest = files.MaxBy(f => f.LastWriteTimeUtc)!;
            var hours = (now - newest.LastWriteTimeUtc).TotalHours;
            var name = Path.GetFileName(folder) is "backup" or "backups" or "Backup" or "Backups" && Path.GetFileName(Path.GetDirectoryName(folder)) is { Length: > 0 } above ? $"{above}-backups" : Path.GetFileName(folder);
            for (var (plain, i) = (name, 2); found.Exists(f => f.Backup.Name == name); i++) name = $"{plain}-{i}";
            var text = string.Create(CultureInfo.InvariantCulture, $"{files.Count} {(files.Count == 1 ? "file" : "files")}, the newest {(hours < 48 ? $"{Math.Max(0, hours):0} hours" : $"{hours / 24:0} days")} old, {Text.Size(newest.Length)}");
            found.Add(new FoundBackup(new WatchedBackup(name.Replace(':', '-'), folder), text) { IsRecent = hours <= new WatchedBackup("", "").MaxAgeHours });
        }

        return found;
    }

    private static bool IsLink(string folder) => new DirectoryInfo(folder).LinkTarget is not null;
}
