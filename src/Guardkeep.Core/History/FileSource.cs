using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text.Json;
using Guardkeep.Platform;

namespace Guardkeep.History;

/// <summary>Which files with settings changed. It only tells their names: what is in them is often secret.</summary>
/// <param name="places">Folders, with everything below them, and single files.</param>
/// <param name="more">Single files that are found while Guardkeep runs, such as those of Docker Compose.</param>
public sealed class FileSource(IReadOnlyList<string> places, IReadOnlyList<string> ignore, TimeProvider clock, Func<CancellationToken, Task<IReadOnlyList<string>>>? more = null) : IEventSource
{
    /// <summary>Files that change by themselves, or that somebody is still writing.</summary>
    private static readonly string[] Noise =
    [
        "*.lock", "*~", "*.sw?", "*.tmp", "*.dpkg-*", "*.ucf-*", "*/passwd-", "*/shadow-", "*/group-", "*/gshadow-", "*/subuid-", "*/subgid-", "/etc/mtab", "/etc/resolv.conf", "/etc/adjtime", "/etc/ld.so.cache",
        "/etc/ssl/certs/*", "/etc/alternatives/*", "/etc/cups/*", "/etc/letsencrypt/archive/*", "/etc/udev/hwdb.bin", "/etc/apparmor.d/cache*", "/etc/rc?.d/*",
    ];

    private const int MostFiles = 20_000;
    private const long MostBytes = 4 << 20;

    /// <summary>An older time comes from where the file was copied from.</summary>
    private static readonly TimeSpan Believable = TimeSpan.FromDays(7);

    private sealed record Kept(DateTime Written, long Length, string Hash);

    private sealed record State(List<string> Folders, SortedDictionary<string, Kept> Files);

    public string Name => "files";

    public static IReadOnlyList<string> UsualPlaces() => OperatingSystem.IsWindows()
        ? [Path.Combine(Environment.SystemDirectory, "drivers", "etc"), Path.Combine(Environment.SystemDirectory, "inetsrv", "config", "applicationHost.config")]
        : ["/etc", "/var/spool/cron", "/usr/local/etc"];

    public async Task<Look> LookAsync(string? before, CancellationToken cancellation)
    {
        var last = before is null ? null : JsonSerializer.Deserialize<State>(before);
        var folders = places.Where(Directory.Exists).ToList();
        var found = folders.SelectMany(FilesIn).Concat(places.Where(File.Exists)).Concat(more is null ? [] : (await more(cancellation)).Where(File.Exists)).Where(IsWanted).Distinct().Take(MostFiles);

        var now = clock.GetUtcNow();
        var files = new SortedDictionary<string, Kept>(StringComparer.Ordinal);
        var changes = new List<(DateTimeOffset At, string Text)>();
        foreach (var path in found)
        {
            var was = last?.Files.GetValueOrDefault(path);
            Kept seen;
            try
            {
                seen = Read(path, was);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Somebody may be writing it right now.
                if (was is not null) files[path] = was;
                continue;
            }

            files[path] = seen;
            DateTimeOffset written = seen.Written;
            var at = written <= now && written > now - Believable ? written : now;
            if (was is not null && was.Hash != seen.Hash) changes.Add((at, $"{path} was changed"));
            // Otherwise it may be new to Guardkeep only.
            else if (was is null && last?.Folders.Any(f => IsIn(path, f)) == true) changes.Add((at, $"{path} is new"));
        }

        if (last is not null && files.Count < MostFiles) changes.AddRange(last.Files.Keys.Where(p => !files.ContainsKey(p) && IsWanted(p) && !IsThere(p)).Select(p => (now, $"{p} was removed")));
        return new Look(JsonSerializer.Serialize(new State(folders, files)), changes.Select(c => Timeline.ListOf(EventKind.Settings, c.At, c.At, [c.Text])).ToList());
    }

    private bool IsWanted(string path) => !Noise.Concat(ignore).Any(p => FileSystemName.MatchesSimpleExpression(p.Replace(@"\", @"\\"), path, ignoreCase: OperatingSystem.IsWindows()));

    private static bool IsIn(string path, string folder) => path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>Also for a link that leads nowhere.</summary>
    private static bool IsThere(string path) => File.Exists(path) || new FileInfo(path).LinkTarget is not null;

    /// <summary>Without following links to folders, which could lead anywhere, also in a circle.</summary>
    private static IEnumerable<string> FilesIn(string folder) => new FileSystemEnumerable<string>(folder, (ref FileSystemEntry e) => e.ToFullPath(), new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.None })
    {
        ShouldRecursePredicate = (ref FileSystemEntry e) => !e.Attributes.HasFlag(FileAttributes.ReparsePoint),
        ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory || e.Attributes.HasFlag(FileAttributes.ReparsePoint),
    };

    /// <summary>A file that was only touched did not change. Its content is read only when its time or size is another one.</summary>
    private static Kept Read(string path, Kept? was)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is { } target) return new Kept(was?.Hash == target ? was.Written : info.LastWriteTimeUtc, 0, target);
        var (written, length) = (info.LastWriteTimeUtc, info.Length);
        if (was is not null && was.Written == written && was.Length == length) return was;
        // Pipes and devices have no length, and reading one could take forever.
        if (length is 0 or > MostBytes) return new Kept(written, length, length == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"{length} {written:O}"));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new Kept(written, length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    /// <summary>The files from which Docker Compose made the containers that are here, with the values beside them.</summary>
    public static async Task<IReadOnlyList<string>> OfComposeAsync(DockerClient docker, CancellationToken cancellation)
    {
        try
        {
            var files = new HashSet<string>(StringComparer.Ordinal);
            foreach (var labels in (await docker.ListAsync(cancellation)).Select(c => c?["Labels"]))
            {
                foreach (var file in (labels?["com.docker.compose.project.config_files"]?.ToString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) files.Add(file.Trim());
                if (labels?["com.docker.compose.project.working_dir"]?.ToString() is { Length: > 0 } folder) files.Add(Path.Combine(folder, ".env"));
            }

            return files.Where(Path.IsPathFullyQualified).ToList();
        }
        catch (ProcessFailedException)
        {
            return [];
        }
    }
}
