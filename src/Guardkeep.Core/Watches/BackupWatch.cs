using System.Globalization;
using System.IO.Enumeration;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>Whether a backup job still leaves new files. It reads names, sizes and dates, and never what is in them.</summary>
public sealed class BackupWatch(BackupSettings backup, TimeProvider clock) : IWatch
{
    /// <summary>A file that changed just now may still be written, so its size says nothing yet.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(5);

    public string Id => $"backup:{backup.Name}";
    public TimeSpan Every => TimeSpan.FromMinutes(5);

    public Task<WatchReading> ReadAsync(CancellationToken cancellation) => Task.Run(Read, cancellation);

    internal WatchReading Read()
    {
        if (!Directory.Exists(backup.Path)) return new WatchReading([Problem($"There is no folder {backup.Path}, or its disk is not mounted.")], [$"Backup {backup.Name}: no folder {backup.Path}"]);

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(backup.Path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = backup.Recursive, IgnoreInaccessible = false }).ToList();
        }
        catch (UnauthorizedAccessException e)
        {
            throw new ProcessFailedException(e.Message);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var (wrong, lines) = (new List<string>(), new List<string>());
        // Every pattern counts by itself: a fresh dump of one database must not hide that the one of another is missing.
        foreach (var pattern in backup.Files.Count > 0 ? backup.Files : ["*"])
        {
            var matching = files.Where(f => FileSystemName.MatchesSimpleExpression(pattern, f.Name)).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            if (matching.Count == 0)
            {
                wrong.Add($"{pattern}: there is no such file in {backup.Path}.");
                lines.Add($"Backup {backup.Name}, {pattern}: no file");
                continue;
            }

            var newest = matching[0];
            var hours = (now - newest.LastWriteTimeUtc).TotalHours;
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Backup {backup.Name}, {pattern}: {Age(hours)} old, {Text.Size(newest.Length)}"));
            if (hours > backup.MaxAgeHours) wrong.Add(string.Create(CultureInfo.InvariantCulture, $"{pattern}: the newest file, {newest.Name}, is {Age(hours)} old; the limit is {backup.MaxAgeHours:0.#} hours."));
            else if (hours < Settled.TotalHours) continue;
            else if (newest.Length == 0 || newest.Length < backup.MinKb * 1024) wrong.Add($"{pattern}: the newest file, {newest.Name}, has only {Text.Size(newest.Length)}.");
            else if (matching.Count > 1 && newest.Length < matching[1].Length * backup.MinPercentOfPrevious / 100)
                wrong.Add($"{pattern}: the newest file, {newest.Name}, has {Text.Size(newest.Length)}, and the one before it {Text.Size(matching[1].Length)}.");
        }

        return new WatchReading(wrong.Count > 0 ? [Problem(string.Join('\n', wrong))] : [], lines);
    }

    private Finding Problem(string details) => new("", $"Backup {backup.Name} is missing or too old", details);

    private static string Age(double hours) => hours < 48 ? string.Create(CultureInfo.InvariantCulture, $"{hours:0.#} hours") : string.Create(CultureInfo.InvariantCulture, $"{hours / 24:0.#} days");
}
