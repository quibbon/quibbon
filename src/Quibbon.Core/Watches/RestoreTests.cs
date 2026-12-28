using System.Globalization;
using System.IO.Enumeration;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Quibbon.Kits;
using Quibbon.Metrics;
using Quibbon.Platform;

namespace Quibbon.Watches;

public enum RestoreState
{
    Restored,

    /// <summary>The backup is of no use.</summary>
    Bad,

    /// <summary>The test itself did not work, which says nothing about the backup.</summary>
    NotTested,
}

/// <summary>How the last test of one backup file ended.</summary>
/// <param name="Pattern">The entry of <see cref="BackupSettings.Files"/>.</param>
/// <param name="With">The settings of the test. Another database or image needs a new one.</param>
/// <param name="Text">In words, and never something from the backup.</param>
public sealed record RestoreResult(string Backup, string Pattern, string With, RestoreState State, DateTimeOffset At, string File, DateTime FileAt, string Text)
{
    public int Tables { get; init; }
    public long Rows { get; init; }
}

/// <summary>
/// Restores the newest dump of a database into a container that exists only for that, and counts what is in it. The container has no
/// network, few rights, limits for memory and processor, and sees the dump and nothing else of the server. What a dump contains, also
/// when it fails, goes nowhere: only the counts, or the code of the error and its line, come out.
/// </summary>
/// <param name="path">Where the results are kept.</param>
public sealed partial class RestoreTests(Settings settings, DockerClient docker, TimeProvider clock, string path, Action<string, object>? audit = null)
{
    public const string Label = "quibbon.restore";
    internal const string Dump = "/quibbon/dump";
    private const int Damaged = 20, Incomplete = 21, Refused = 22;
    private const long Gigabyte = 1L << 30;

    /// <summary>A file that changed just now may still be written.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(5), StartWithin = TimeSpan.FromMinutes(5), Quick = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private readonly HashSet<string> _wanted = new(StringComparer.Ordinal);
    private IReadOnlyList<RestoreResult> _results = OwnFile.Read<List<RestoreResult>>(path) ?? [];
    private volatile string? _running;

    /// <summary>For the tests, where a container needs no minutes.</summary>
    internal TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(2);

    [GeneratedRegex(@"^(\d{1,12}) ([A-Z0-9]{3,10})$", RegexOptions.Multiline)]
    private static partial Regex LineAndCode();

    /// <summary>The name of the backup that is being tested now, or null.</summary>
    public string? Running => _running;

    public bool IsWanted(string backup)
    {
        lock (_lock) return _wanted.Contains(backup);
    }

    public IReadOnlyList<RestoreResult> Of(BackupSettings backup) => backup.Test is not { } test ? [] : _results.Where(r => r.Backup == backup.Name && r.With == test.ToString() && Patterns(backup).Contains(r.Pattern)).ToList();

    /// <summary>Has a backup tested within a minute, whatever the time.</summary>
    /// <exception cref="RejectedException">It has no test.</exception>
    public void Want(string backup)
    {
        if (!settings.Monitor.Backups.Exists(b => b.Name == backup && b.Test is not null)) throw new RejectedException("This backup has no restore test.");
        lock (_lock) _wanted.Add(backup);
    }

    /// <summary>Tests what is due, one after the other.</summary>
    public async Task RunDueAsync(CancellationToken cancellation)
    {
        foreach (var backup in settings.Monitor.Backups.Where(b => b.Test is not null).ToList())
        {
            bool wanted;
            lock (_lock) wanted = _wanted.Remove(backup.Name);
            foreach (var pattern in Patterns(backup))
            {
                var file = Newest(backup, pattern);
                // That there is none is what the watch of the backup says.
                if (file is null || (!wanted && !IsDue(backup, pattern, file))) continue;
                _running = backup.Name;
                        RestoreResult result;
                try
                {
                    result = await TestAsync(backup, pattern, file, cancellation);
                }
                finally
                {
                    _running = null;
                }

                audit?.Invoke("restore_test", new { result.Backup, result.File, State = result.State.ToString(), result.Tables, result.Rows, result.Text });
                Keep(result);
            }
        }
    }

    private bool IsDue(BackupSettings backup, string pattern, FileInfo file)
    {
        if (Of(backup).FirstOrDefault(r => r.Pattern == pattern) is not { } last) return true;
        var since = clock.GetUtcNow() - last.At;
        return since >= TimeSpan.FromDays(backup.Test!.EveryDays) || (last.State == RestoreState.NotTested && since >= TimeSpan.FromDays(1))
            // Whether the backup is right again should not take a week to know.
            || (last.State == RestoreState.Bad && file.LastWriteTimeUtc != last.FileAt);
    }

    private void Keep(RestoreResult result)
    {
        var known = settings.Monitor.KnownBackups().Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        _results = [.. _results.Where(r => known.Contains(r.Backup) && !(r.Backup == result.Backup && r.Pattern == result.Pattern)), result];
        OwnFile.Write(path, _results);
    }

    private static IReadOnlyList<string> Patterns(BackupSettings backup) => backup.Files.Count > 0 ? backup.Files : ["*"];

    /// <summary>Links are left out: whoever may write to the folder could let one point to any file of the server.</summary>
    private FileInfo? Newest(BackupSettings backup, string pattern)
    {
        try
        {
            var latest = clock.GetUtcNow().UtcDateTime - Settled;
            return new DirectoryInfo(backup.Path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = backup.Recursive, AttributesToSkip = FileAttributes.ReparsePoint })
                .Where(f => f.LinkTarget is null && f.LastWriteTimeUtc <= latest && FileSystemName.MatchesSimpleExpression(pattern, f.Name)).MaxBy(f => f.LastWriteTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal async Task<RestoreResult> TestAsync(BackupSettings backup, string pattern, FileInfo file, CancellationToken cancellation)
    {
        var test = backup.Test!;
        var started = clock.GetUtcNow();
        RestoreResult Result(RestoreState state, string text) => new(backup.Name, pattern, test.ToString(), state, clock.GetUtcNow(), file.Name, file.LastWriteTimeUtc, text);

        try
        {
            var (restore, image) = await FindAsync(test, cancellation);
            var (program, isSmall) = Reader(file);
            var disk = await RequireRoomAsync(file, isSmall, test, cancellation);
            await RemoveLeftoversAsync(cancellation);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromMinutes(test.TimeoutMinutes));
            string? id = null;
            try
            {
                id = await docker.CreateAsync($"quibbon-restore-{Guid.NewGuid():N}"[..30], Container(image, file.FullName, restore, test), limit.Token);
                await docker.StartAsync(id, limit.Token);
                await UntilReadyAsync(id, restore, limit.Token);
                await RequireAsync(id, ["head", "-c", "1", Dump], "The container may not read the file. With SELinux or rootless Docker, this test cannot be used.", limit.Token);
                await RequireAsync(id, ["sh", "-c", $"command -v {program[0]}"], $"The image has no {program[0]}, with which the file was packed.", limit.Token);

                var load = docker.RunAsync(id, "0", Script(restore.Load, program), Timeout.InfiniteTimeSpan, limit.Token);
                // A dump can be much larger than its file. The server matters more than this test.
                while (await Task.WhenAny(load, Task.Delay(Poll, limit.Token)) != load)
                    if (Free(disk) < Gigabyte)
                    {
                        await limit.CancelAsync();
                        await Task.WhenAny(load);
                        throw new ProcessFailedException("The test was stopped, because less than 1 GB of the disk was free.");
                    }

                var loaded = await load;
                if (loaded.ExitCode != 0) return Result(loaded.ExitCode is Damaged or Incomplete or Refused ? RestoreState.Bad : RestoreState.NotTested, Reason(loaded));

                var counted = await docker.RunAsync(id, "0", Script(restore.Count, program), Timeout.InfiniteTimeSpan, limit.Token);
                var lines = counted.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var counts = lines.Select(l => long.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out var rows) ? rows : -1).ToList();
                if (counted.ExitCode != 0 || counts.Contains(-1)) return Result(RestoreState.NotTested, "It was restored, but its tables could not be counted.");

                var (tables, sum) = (counts.Count, counts.Sum());
                var before = Of(backup).FirstOrDefault(r => r.Pattern == pattern);
                var what = string.Create(CultureInfo.InvariantCulture, $"{tables:N0} {(tables == 1 ? "table" : "tables")} with {sum:N0} {(sum == 1 ? "row" : "rows")}");
                var minutes = (clock.GetUtcNow() - started).TotalMinutes;
                var result = tables == 0 ? Result(RestoreState.Bad, "It was restored without an error, but there is no table in it.")
                    : sum < test.MinRows ? Result(RestoreState.Bad, string.Create(CultureInfo.InvariantCulture, $"It was restored without an error, but has only {what}. The limit is {test.MinRows:N0}."))
                    : before is { Rows: > 0 } && sum < before.Rows * backup.MinPercentOfPrevious / 100 ? Result(RestoreState.Bad, string.Create(CultureInfo.InvariantCulture, $"It was restored without an error, but has only {what}. The one that was tested before had {before.Rows:N0} rows."))
                    : Result(RestoreState.Restored, string.Create(CultureInfo.InvariantCulture, $"{what}, restored in {(minutes < 1 ? "less than a minute" : $"{minutes:0} min")}"));
                return result with { Tables = tables, Rows = sum };
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                return Result(RestoreState.NotTested, $"It took longer than {test.TimeoutMinutes} minutes.");
            }
            finally
            {
                // Also when Quibbon stops. What is left after a crash goes before the next test.
                if (id is not null) await RemoveAsync(id);
            }
        }
        catch (Exception e) when (e is ProcessFailedException or IOException or UnauthorizedAccessException)
        {
            return Result(RestoreState.NotTested, Text.OneLine(e.Message, 300));
        }
    }

    private static string Reason(ProcessResult result)
    {
        var where = LineAndCode().Match(result.Output) is { Success: true } m ? $" The first error is {m.Groups[2].Value}, in line {m.Groups[1].Value} of the dump." : "";
        return result.ExitCode switch
        {
            Damaged => "The file is damaged: it cannot be unpacked to its end.",
            Incomplete => "The dump stops before its end, so a part is missing.",
            Refused => $"The database could not load all of it.{where} To see more, restore it by hand into an empty database.",
            _ => $"The test failed with exit code {result.ExitCode}.",
        };
    }

    private async Task<(KitRestore Restore, string Image)> FindAsync(RestoreTestSettings test, CancellationToken cancellation)
    {
        if (test.Database.Length == 0)
        {
            var named = settings.KnownKits.FirstOrDefault(k => k.Name == test.Kit)?.Restore ?? throw new ProcessFailedException($"The kit {test.Kit} cannot restore anything.");
            return (named, await docker.ImageAsync(test.Image, cancellation) ?? throw new ProcessFailedException($"The image {test.Image} is not on this server. Run: docker pull {test.Image}"));
        }

        if (settings.AllKitPlaces().FirstOrDefault(p => p.Name == test.Database) is not { } place) throw new ProcessFailedException($"The database {test.Database} is no longer watched, so its version is not known.");
        if (place.Kit.Restore is not { } restore) throw new ProcessFailedException($"The kit {place.Kit.Name} cannot restore anything.");
        if (place.Use.In.Length == 0) throw new ProcessFailedException($"{test.Database} is not in a container. Name a kit and an image instead.");
        var container = await docker.InspectAsync(ServiceNames.Plain(place.Use.In), cancellation) ?? throw new ProcessFailedException($"There is no container {ServiceNames.Plain(place.Use.In)}.");
        return (restore, container["Image"]?.ToString() ?? throw new ProcessFailedException("Docker does not say which image the database has."));
    }

    /// <returns>The program that unpacks the file, and whether what comes out is much larger.</returns>
    private static (string[] Program, bool IsSmall) Reader(FileInfo file)
    {
        var start = new byte[24];
        using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) _ = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        bool Is(ReadOnlySpan<byte> magic) => start.AsSpan().StartsWith(magic);
        return Is([0x1f, 0x8b]) ? (["gzip", "-dc"], true) : Is([0xfd, 0x37, 0x7a, 0x58, 0x5a]) ? (["xz", "-dc"], true) : Is([0x28, 0xb5, 0x2f, 0xfd]) ? (["zstd", "-dcq"], true) : Is("BZh"u8) ? (["bzip2", "-dc"], true)
            : Is("PK\x03\x04"u8) || Is("7z\xbc\xaf"u8) || Is("Rar!"u8) ? throw new ProcessFailedException("A zip, 7z or rar file cannot be tested. Use gzip, xz, zstd or bzip2.")
            : Is("Salted__"u8) || Is("age-encryption.org"u8) || Is("-----BEGIN PGP"u8) ? throw new ProcessFailedException("The file is encrypted, so it cannot be tested.")
            : (["cat"], Is("PGDMP"u8));
    }

    /// <returns>A folder on the disk that the container will use.</returns>
    private async Task<string> RequireRoomAsync(FileInfo file, bool isSmall, RestoreTestSettings test, CancellationToken cancellation)
    {
        var folder = await docker.RootAsync(cancellation) is { } root && Path.IsPathFullyQualified(root) ? root : Path.GetPathRoot(file.FullName)!;
        while (!Directory.Exists(folder) && Path.GetDirectoryName(folder) is { } above) folder = above;
        var (needed, free) = (file.Length * (isSmall ? 10 : 2) + 2 * Gigabyte, Free(folder));
        if (free < needed) throw new ProcessFailedException($"The test may need {Text.Size(needed)} on the disk of Docker, and {Text.Size(free)} are free.");
        var memory = MetricsReader.ReadMemory().Available;
        // The database seldom takes all that it may.
        if (memory < test.MemoryMb * 1024L * 1024 * 3 / 4) throw new ProcessFailedException($"The test may take {test.MemoryMb} MB of memory, and only {Text.Size(memory)} are free.");
        return folder;
    }

    private static long Free(string folder) => new DriveInfo(folder).AvailableFreeSpace;

    private static JsonObject Container(string image, string file, KitRestore restore, RestoreTestSettings test) => new()
    {
        ["Image"] = image,
        ["Env"] = new JsonArray([.. restore.Environment.Select(e => JsonValue.Create($"{e.Key}={e.Value}"))]),
        ["Cmd"] = new JsonArray([.. restore.Arguments.Select(a => JsonValue.Create(a))]),
        ["Labels"] = new JsonObject { [Label] = "1" },
        ["Healthcheck"] = new JsonObject { ["Test"] = new JsonArray("NONE") },
        ["HostConfig"] = new JsonObject
        {
            ["NetworkMode"] = "none",
            ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "bind", ["Source"] = file, ["Target"] = Dump, ["ReadOnly"] = true }),
            ["Memory"] = test.MemoryMb * 1024L * 1024,
            ["MemorySwap"] = test.MemoryMb * 1024L * 1024,
            ["NanoCpus"] = 1_000_000_000,
            ["PidsLimit"] = 512,
            ["ShmSize"] = 128L * 1024 * 1024,
            ["CapDrop"] = new JsonArray("ALL"),
            // The images start as root, hand their folder to the account of the database, and change to it.
            ["CapAdd"] = new JsonArray("CHOWN", "DAC_OVERRIDE", "FOWNER", "SETGID", "SETUID"),
            ["SecurityOpt"] = new JsonArray("no-new-privileges"),
            ["LogConfig"] = new JsonObject { ["Type"] = "none" },
        },
    };

    private async Task UntilReadyAsync(string id, KitRestore restore, CancellationToken cancellation)
    {
        var started = clock.GetTimestamp();
        while ((await docker.RunAsync(id, "0", restore.Ready, Quick, cancellation)).ExitCode != 0)
        {
            await Task.Delay(Poll, cancellation);
            if ((await docker.InspectAsync(id, cancellation))?["State"]?[nameof(Running)]?.GetValue<bool>() != true) throw new ProcessFailedException("The database for the test did not start. More memory for the test may help (memoryMb).");
            if (clock.GetElapsedTime(started) > StartWithin) throw new ProcessFailedException("The database for the test did not start within 5 minutes.");
        }
    }

    private async Task RequireAsync(string id, IReadOnlyList<string> command, string otherwise, CancellationToken cancellation)
    {
        if ((await docker.RunAsync(id, "0", command, Quick, cancellation)).ExitCode != 0) throw new ProcessFailedException(otherwise);
    }

    private static IReadOnlyList<string> Script(IReadOnlyList<string> lines, string[] program) => ["sh", "-c", string.Join('\n', lines).Replace("{unpack}", string.Join(' ', program), StringComparison.Ordinal)];

    private async Task RemoveLeftoversAsync(CancellationToken cancellation)
    {
        foreach (var label in (string[])[Label, "guardkeep.restore"]) // The second is from before version 0.46.0.
            foreach (var container in await docker.LabelledAsync(label, cancellation)) await docker.RemoveAsync(container, cancellation);
    }

    private async Task RemoveAsync(string id)
    {
        try
        {
            await docker.RemoveAsync(id, CancellationToken.None);
        }
        catch (ProcessFailedException)
        {
            // The next test tries again.
        }
    }
}

/// <summary>Says what the tests found. The tests take minutes, so they do not run in here.</summary>
public sealed class RestoreWatch(BackupSettings backup, RestoreTests tests) : IWatch
{
    public const string Name = "restore";

    public string Id => $"{Name}:{backup.Name}";
    /// <summary>It only reads what is known, and somebody may have asked for a test.</summary>
    public TimeSpan Every => TimeSpan.FromSeconds(10);

    public Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var results = tests.Of(backup);
        var lines = results.Where(r => r.State == RestoreState.Restored).Select(r => string.Create(CultureInfo.InvariantCulture, $"Restore of {backup.Name}: {r.File} on {r.At:yyyy-MM-dd}, {r.Text}")).ToList();
        if (tests.Running == backup.Name) lines.Insert(0, $"Restore of {backup.Name}: being tested now");
        else if (results.Count == 0 || tests.IsWanted(backup.Name)) lines.Insert(0, $"Restore of {backup.Name}: the test starts soon");
        Finding? Of(RestoreState state, string name, string title) => results.Where(r => r.State == state).Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.File}, tested on {r.At:yyyy-MM-dd HH:mm} UTC: {r.Text}")).ToList() is { Count: > 0 } wrong
            ? new Finding(name, title, string.Join('\n', wrong)) : null;
        List<Finding?> findings = [Of(RestoreState.Bad, "bad", $"Backup {backup.Name} cannot be used"), Of(RestoreState.NotTested, "untested", $"Backup {backup.Name} could not be tested")];
        return Task.FromResult(new WatchReading(findings.OfType<Finding>().ToList(), lines));
    }
}
