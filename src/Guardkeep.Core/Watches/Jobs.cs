using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>Something that runs from time to time and calls Guardkeep at its end, such as a nightly import.</summary>
/// <param name="Key">Secret. Whoever knows it can say that the job ran, and nothing else.</param>
/// <param name="EveryMinutes">How often it runs.</param>
/// <param name="LateMinutes">How long after that it may still report.</param>
/// <param name="Since">When it was added, or changed the last time. Until its first report, the time counts from here.</param>
public sealed record Job(string Id, string Key, string Name, double EveryMinutes, double LateMinutes, DateTimeOffset Since)
{
    public DateTimeOffset? LastAt { get; init; }

    /// <summary>How the program ended, as it said itself. Empty or 0 is fine.</summary>
    public string LastCode { get; init; } = "";
    public DateTimeOffset? LastFineAt { get; init; }

    public bool HasFailed => LastAt is not null && LastCode is not ("" or "0");

    public DateTimeOffset DueAt => (LastAt is { } last && last > Since ? last : Since) + TimeSpan.FromMinutes(EveryMinutes + LateMinutes);
}

/// <param name="Id">Empty for a new one.</param>
public sealed record JobChange(string Id, string Name, double EveryMinutes, double LateMinutes);

/// <summary>Knows the jobs that report in, and when they did.</summary>
public sealed class JobBook
{
    private const int Most = 100, MostName = 60;
    private const double Year = 366 * 24 * 60;

    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private ImmutableList<Job> _jobs;

    public JobBook(string path, TimeProvider clock)
    {
        (_path, _clock) = (path, clock);
        _jobs = OwnFile.Read<ImmutableList<Job>>(path) is { } kept && !kept.Contains(null!) ? kept : [];
    }

    public IReadOnlyList<Job> All => _jobs;

    /// <summary>Something changed, so it is worth looking again at once.</summary>
    public event Action? Changed;

    /// <exception cref="RejectedException">The name or a time is not allowed.</exception>
    public Job Save(JobChange change)
    {
        var name = change.Name.Trim();
        if (name.Length is 0 or > MostName || Text.OneLine(name, MostName) != name) throw new RejectedException($"A job needs a name of at most {MostName} characters.");
        if (change.EveryMinutes is not (>= 1 and <= Year)) throw new RejectedException("A job must run at least once a year, and at most once a minute.");
        if (change.LateMinutes is not (>= 1 and <= Year)) throw new RejectedException("A job needs at least one minute to report.");
        Job job;
        lock (_lock)
        {
            var old = change.Id.Length == 0 ? null : _jobs.Find(j => j.Id == change.Id) ?? throw new RejectedException("This job is no longer there.");
            if (_jobs.Exists(j => j.Id != change.Id && j.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new RejectedException($"There is already a job named {name}.");
            if (old is null && _jobs.Count >= Most) throw new RejectedException($"There are {Most} jobs already.");
            job = (old ?? new Job(RandomNumberGenerator.GetHexString(8, lowercase: true), RandomNumberGenerator.GetHexString(32, lowercase: true), name, 0, 0, default))
                with { Name = name, EveryMinutes = change.EveryMinutes, LateMinutes = change.LateMinutes, Since = _clock.GetUtcNow() };
            Keep(old is null ? _jobs.Add(job) : _jobs.Replace(old, job));
        }

        Changed?.Invoke();
        return job;
    }

    /// <returns>The job, or null when it is not there.</returns>
    public Job? Remove(string id)
    {
        Job? job;
        lock (_lock)
        {
            job = _jobs.Find(j => j.Id == id);
            if (job is null) return null;
            Keep(_jobs.Remove(job));
        }

        Changed?.Invoke();
        return job;
    }

    /// <param name="code">What the program ended with. Text is a failure too: systemd says for example TERM.</param>
    /// <returns>False when nobody knows this key.</returns>
    public bool Report(string key, string code)
    {
        lock (_lock)
        {
            if (_jobs.Find(j => CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(j.Key), System.Text.Encoding.UTF8.GetBytes(key))) is not { } job) return false;
            var now = _clock.GetUtcNow();
            var next = job with { LastAt = now, LastCode = code };
            Keep(_jobs.Replace(job, next.HasFailed ? next : next with { LastFineAt = now }));
        }

        Changed?.Invoke();
        return true;
    }

    private void Keep(ImmutableList<Job> jobs)
    {
        OwnFile.Write(_path, jobs);
        _jobs = jobs;
    }
}

/// <summary>Whether every job reported in time, and ended well.</summary>
public sealed class JobWatch(JobBook book, TimeProvider clock) : IWatch
{
    public const string Name = "jobs";

    public string Id => Name;
    public TimeSpan Every => TimeSpan.FromSeconds(30);

    public Task<WatchReading> ReadAsync(CancellationToken cancellation) => Task.FromResult(Read());

    internal WatchReading Read()
    {
        var now = clock.GetUtcNow();
        var (wrong, lines) = (new List<Finding>(), new List<string>());
        foreach (var job in book.All)
        {
            var last = job.LastAt is { } at ? $"last report {Describe(now - at)} ago" : "no report yet";
            lines.Add($"Job {job.Name}: {last}{(job.HasFailed ? $", ended with {job.LastCode}" : "")}");
            var fine = job.LastFineAt is { } good ? $" It last ended well {Describe(now - good)} ago." : " It never reported that it ended well.";
            if (now > job.DueAt)
                wrong.Add(new Finding(job.Id, $"Job {job.Name} did not report", $"It should run every {Describe(TimeSpan.FromMinutes(job.EveryMinutes))} and report at most {Describe(TimeSpan.FromMinutes(job.LateMinutes))} later: {last}.{fine} "
                    + "Either it did not run, it still runs, or it could not reach Guardkeep at its end."));
            else if (job.HasFailed) wrong.Add(new Finding(job.Id, $"Job {job.Name} failed", $"It reported {Describe(now - job.LastAt!.Value)} ago that it ended with {job.LastCode}; 0 would be fine.{fine}"));
        }

        return new WatchReading(wrong, lines);
    }

    public static string Describe(TimeSpan time)
    {
        var (number, unit) = time.TotalMinutes < 120 ? (Math.Round(Math.Max(0, time.TotalMinutes)), "minute") : time.TotalHours < 48 ? (Math.Round(time.TotalHours, 1), "hour") : (Math.Round(time.TotalDays, 1), "day");
        return string.Create(CultureInfo.InvariantCulture, $"{number} {unit}{(number == 1 ? "" : "s")}");
    }
}
