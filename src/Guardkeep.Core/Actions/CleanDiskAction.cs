using System.IO.Enumeration;
using Guardkeep.Platform;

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
        // The folder can have become a link since the plan.
        Check(target);
        var (count, bytes, failed) = OldFiles.Delete(target.Path, target.Recursive, IsOld(target), cancellation);
        var message = $"Deleted {count} files and freed {Text.Size(bytes)}.{(failed > 0 ? $" {failed} files are in use or protected and were left." : "")}";
        return count == 0 ? throw new ActionFailedException(message) : message;
    }

    private IEnumerable<FileInfo> Find(CleanupTarget target)
    {
        Check(target);
        var root = new DirectoryInfo(target.Path);
        return root.Exists ? root.EnumerateFiles("*", OldFiles.Options(target.Recursive)).Where(IsOld(target)) : [];
    }

    /// <exception cref="RejectedException">The directory itself was swapped for a link to somewhere else.</exception>
    private static void Check(CleanupTarget target)
    {
        if (new DirectoryInfo(target.Path) is { Exists: true, LinkTarget: not null }) throw new RejectedException($"{target.Path} is a link, so it is not cleaned.");
    }

    private Func<FileInfo, bool> IsOld(CleanupTarget target)
    {
        var before = clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(target.OlderThanDays);
        return f => FileSystemName.MatchesSimpleExpression(target.Pattern, f.Name) && f.LastWriteTimeUtc < before;
    }
}
