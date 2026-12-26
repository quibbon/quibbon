using System.IO.Enumeration;

namespace Guardkeep.Actions;

/// <summary>Deletes old files from a place the operator listed. Only files, only by the listed pattern and age, never through links.</summary>
public sealed class CleanDiskAction(HarnessSettings settings, TimeProvider clock) : IServerAction
{
    public string Name => "clean_disk";
    public string Description => "Frees disk space by deleting old files from one of the cleanup targets. The files cannot be restored.";
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("target", $"What to clean: {string.Join("; ", settings.Cleanup.Select(Describe))}", settings.Cleanup.Select(c => c.Name).ToList())];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var target = settings.Cleanup.First(c => c.Name == arguments["target"]);
        var (count, bytes) = (0, 0L);
        foreach (var file in Find(target))
        {
            cancellation.ThrowIfCancellationRequested();
            count++;
            bytes += file.Length;
        }

        if (count == 0) throw new RejectedException($"The cleanup target {target.Name} has no files to delete now.");

        // The numbers are not part of the preview: they change by the minute, and the rule for what is deleted does not.
        var preview = $"Permanently delete files: {Describe(target)}.";
        return Task.FromResult(new ActionPlan(preview, token => Task.Run(() => Delete(target, token), token)) { Estimate = $"{count} files, {Text.Size(bytes)}, when this was proposed." });
    }

    private static string Describe(CleanupTarget target) =>
        $"{target.Name} = {Path.Combine(target.Path, target.Pattern)}{(target.Recursive ? " and subdirectories" : "")}, older than {target.OlderThanDays:0.##} days";

    private string Delete(CleanupTarget target, CancellationToken cancellation)
    {
        var (count, bytes, failed) = (0, 0L, 0);
        foreach (var file in Find(target).ToList())
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var size = file.Length;
                file.Delete();
                count++;
                bytes += size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        var message = $"Deleted {count} files and freed {Text.Size(bytes)}.{(failed > 0 ? $" {failed} files are in use or protected and were left." : "")}";
        return count == 0 ? throw new ActionFailedException(message) : message;
    }

    private IEnumerable<FileInfo> Find(CleanupTarget target)
    {
        var root = new DirectoryInfo(target.Path);
        if (!root.Exists) return [];
        // The directory itself could have been swapped for a link to somewhere else.
        if (root.LinkTarget is not null) throw new RejectedException($"{target.Path} is a link, so it is not cleaned.");

        var options = new EnumerationOptions { RecurseSubdirectories = target.Recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        var before = clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(target.OlderThanDays);
        return root.EnumerateFiles("*", options).Where(f => FileSystemName.MatchesSimpleExpression(target.Pattern, f.Name) && f.LastWriteTimeUtc < before);
    }
}
