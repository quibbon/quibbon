using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Quibbon.Incidents;
using Quibbon.Platform;
using Quibbon.Probes;
using static Quibbon.Platform.WindowsShell;

namespace Quibbon.Watches;

/// <summary>One instance of SQL Server: databases that are offline or damaged, old backups, logs that are full, queries that block others, and failed jobs.</summary>
public sealed class SqlServerWatch(string instance, SqlServerSettings settings, SqlServer server) : IWatch
{
    public const string Name = "sql";

    /// <summary>Those below belong to SQL Server itself.</summary>
    private const int FirstOwnDatabase = 5;
    private const double FullPercent = 90;
    private const int Express = 4;

    /// <summary>Jobs and backups are in msdb. The backups of a mirrored database may be made on another server, so they are not judged here.</summary>
    private static readonly Dictionary<string, string> Queries = new()
    {
        ["server"] = "select cast(serverproperty('EngineEdition') as int) edition, cast(serverproperty('ProductMajorVersion') as int) version, has_perms_by_name(null, null, 'VIEW SERVER STATE') sees",
        ["databases"] = "select database_id id, name, state, state_desc, recovery_model recovery, datediff(hour, create_date, getdate()) hours, case when source_database_id is not null or replica_id is not null or is_in_standby = 1 then 1 else 0 end special from sys.databases where name not in ('tempdb', 'model')",
        ["backups"] = "select database_name name, datediff(hour, max(case when type in ('D', 'I') then backup_finish_date end), getdate()) data_hours, datediff(hour, max(case when type = 'L' then backup_finish_date end), getdate()) log_hours from msdb.dbo.backupset group by database_name",
        ["files"] = "select db_name(database_id) name, type, sum(cast(size as bigint)) * 8 kb, sum(cast(case when growth = 0 then size else max_size end as bigint)) * 8 most_kb, max(case when growth > 0 and max_size in (-1, 268435456) then 1 else 0 end) endless from sys.master_files where type in (0, 1) group by database_id, type",
        ["logs"] = "select rtrim(instance_name) name, cntr_value used_kb from sys.dm_os_performance_counters where object_name like '%:Databases%' and counter_name = 'Log File(s) Used Size (KB)'",
        ["blocked"] = "select count(*) waiting, coalesce(max(wait_time), 0) / 1000 seconds from sys.dm_exec_requests where blocking_session_id > 0",
        ["jobs"] = "select j.name, s.last_run_outcome outcome, s.last_run_date day, s.last_run_time time, s.last_outcome_message message, case when exists (select 1 from msdb.dbo.sysjobschedules x join msdb.dbo.sysschedules y on y.schedule_id = x.schedule_id where x.job_id = j.job_id and y.enabled = 1) then 1 else 0 end planned from msdb.dbo.sysjobs j join msdb.dbo.sysjobservers s on s.job_id = j.job_id where j.enabled = 1",
        ["agent"] = "select status from sys.dm_server_services where servicename like 'SQL Server Agent%'",
        ["damaged"] = "select db_name(database_id) name, count(*) pages from msdb.dbo.suspect_pages where event_type in (1, 2, 3) group by database_id",
    };

    public string Id => $"{Name}:{instance}";

    /// <summary>Each look starts a program that needs a second.</summary>
    public TimeSpan Every => TimeSpan.FromMinutes(5);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation) => Judge(await server.AskAsync(instance, Queries, cancellation));

    internal WatchReading Judge(SqlAnswer answer)
    {
        var title = SqlServer.TitleOf(instance);
        var findings = new List<Finding>();
        if (answer.NotAllowed.Count > 0 || answer.Of("server").Any(s => NumberOf(s, "sees") == 0)) findings.Add(NotAllowed(title));
        var all = answer.Of("databases").Where(d => !settings.IgnoreDatabases.Contains(TextOf(d, "name"), StringComparer.OrdinalIgnoreCase)).ToList();
        foreach (var database in all.Where(d => NumberOf(d, "state") is >= 2 and not 7)) findings.Add(NotOnline(title, database));
        var own = all.Where(d => NumberOf(d, "id") >= FirstOwnDatabase && NumberOf(d, "state") == 0 && NumberOf(d, "special") == 0).ToList();
        if (answer.Has("backups")) findings.AddRange(Backups(title, own, answer.Of("backups")));
        findings.AddRange(Space(title, all, answer));
        foreach (var damage in answer.Of("damaged").Where(d => all.Exists(a => TextOf(a, "name") == TextOf(d, "name"))))
            findings.Add(new Finding($"damaged-{TextOf(damage, "name")}", $"The database {TextOf(damage, "name")} on {title} has damaged pages", $"SQL Server could not read {NumberOf(damage, "pages")} pages of it correctly. Often a disk is failing. Keep the backups that you have, and do not overwrite them. Run DBCC CHECKDB to see what is damaged. SQL Server remembers this in msdb.dbo.suspect_pages until somebody deletes it there."));
        if (settings.BlockedSeconds > 0 && answer.Of("blocked") is [var blocked, ..] && NumberOf(blocked, "seconds") >= settings.BlockedSeconds)
            findings.Add(new Finding("blocked", $"Queries on {title} wait for another one", $"{NumberOf(blocked, "waiting")} queries wait for a lock that another one holds, the longest for {NumberOf(blocked, "seconds")} seconds. Whoever uses them sees nothing, or an error after some time."));
        findings.AddRange(Jobs(title, answer));

        var lines = new List<string> { $"{title}: {all.Count(d => NumberOf(d, "state") == 0)} of {all.Count} databases online, {answer.Of("blocked").Sum(b => NumberOf(b, "waiting"))} queries wait for another one" };
        if (answer.Failed.Count > 0) lines.Add($"{title} did not answer everything: {Text.OneLine(string.Join("; ", answer.Failed), 300)}");
        return new WatchReading(findings, lines);
    }

    private static Finding NotAllowed(string title)
    {
        var why = $"Windows lets Quibbon in as {SqlServer.Account}, but {title} does not show it everything, such as failed jobs, blocked queries and full logs. So it cannot warn you about them.";
        return new Finding("not-allowed", $"Quibbon may not look into {title}", why)
        {
            ByRules = new Diagnosis(why, "This is so on every new SQL Server. No AI was needed to know it.", "high")
            {
                Steps =
                [
                    new ManualStep("Run this once in SQL Server Management Studio, signed in as an administrator of SQL Server. It only gives rights to read the state of the server and the history of its jobs and backups, not your tables. Quibbon and its AI then also see the text of queries that run.", SqlServer.Grant.Trim()),
                    new ManualStep("If Quibbon should not look into SQL Server, set monitor.sqlServer.enabled to false in the settings instead.", ""),
                ],
            },
        };
    }

    private static Finding NotOnline(string title, JsonNode database)
    {
        var (name, state) = (TextOf(database, "name"), NumberOf(database, "state"));
        // While it starts, it is recovering for a moment.
        return new Finding($"state-{name}", $"The database {name} on {title} is not online", $"Its state is {TextOf(database, "state_desc")}.{(state switch
        {
            2 => " It repairs itself after a start, and that takes long.",
            3 or 4 => " SQL Server could not open it, often because a file is missing, damaged, or the disk is full. The error log of SQL Server says why.",
            5 => " Somebody put it into this state to repair it.",
            _ => $" If somebody switched it off on purpose, add \"{name}\" to monitor.sqlServer.ignoreDatabases.",
        })}", state == 2 ? 15 : 0);
    }

    private IEnumerable<Finding> Backups(string title, List<JsonNode> own, IReadOnlyList<JsonNode> backups)
    {
        if (settings.BackupHours <= 0) yield break;
        // One that is new gets the time until the next backup.
        var old = own.Where(d => NumberOf(d, "hours") > settings.BackupHours).Select(d => (Name: TextOf(d, "name"), Recovery: NumberOf(d, "recovery"), Last: backups.FirstOrDefault(b => TextOf(b, "name").Equals(TextOf(d, "name"), StringComparison.OrdinalIgnoreCase)))).ToList();
        const string Else = "SQL Server knows only the backups that it makes itself. If another program copies the files while SQL Server is stopped, set monitor.sqlServer.backupHours to 0.";
        if (old.Count > 1 && old.TrueForAll(d => TextOf(d.Last, "data_hours").Length == 0))
        {
            yield return new Finding("no-backups", $"{title} makes no backups", $"Not one of its {old.Count} databases was ever backed up: {Text.OneLine(string.Join(", ", old.Select(d => d.Name)), 500)}. {Else}");
            yield break;
        }

        foreach (var (name, recovery, last) in old)
        {
            var never = TextOf(last, "data_hours").Length == 0;
            if (never || NumberOf(last, "data_hours") > settings.BackupHours)
                yield return new Finding($"backup-{name}", $"The database {name} on {title} has no fresh backup", $"{(never ? "It was never backed up." : string.Create(CultureInfo.InvariantCulture, $"The last backup was {NumberOf(last, "data_hours")} hours ago, and {settings.BackupHours:0.#} are allowed."))} {Else} To leave out this one, add it to monitor.sqlServer.ignoreDatabases.");
            // Without a full backup, its log empties itself. 3 is the simple recovery model, where it always does.
            else if (settings.LogBackupHours > 0 && recovery != 3 && (TextOf(last, "log_hours").Length == 0 || NumberOf(last, "log_hours") > settings.LogBackupHours))
                yield return new Finding($"log-{name}", $"The log of the database {name} on {title} is not backed up", $"{(TextOf(last, "log_hours").Length == 0 ? "That never happened" : $"The last time was {NumberOf(last, "log_hours")} hours ago")}, and its recovery model is {(recovery == 1 ? "FULL" : "BULK_LOGGED")}. So the log grows until the disk is full. Either back up the log regularly, or, if it is enough to go back to the last backup, set the recovery model to SIMPLE.");
        }
    }

    private static IEnumerable<Finding> Space(string title, List<JsonNode> all, SqlAnswer answer)
    {
        var used = answer.Of("logs").DistinctBy(l => TextOf(l, "name")).ToDictionary(l => TextOf(l, "name"), l => NumberOf(l, "used_kb"));
        var server = answer.Of("server") is [var first, ..] ? first : null;
        // SQL Server 2025 raised it.
        var limit = NumberOf(server, "edition") != Express ? 0 : (NumberOf(server, "version") >= 17 ? 50L : 10L) << 20;
        foreach (var file in answer.Of("files").Where(f => all.Exists(d => TextOf(d, "name") == TextOf(f, "name"))))
        {
            var (name, isLog, most) = (TextOf(file, "name"), NumberOf(file, "type") == 1, NumberOf(file, "most_kb"));
            if (isLog && NumberOf(file, "endless") == 0 && most > 0 && used.GetValueOrDefault(name) * 100.0 / most is > FullPercent and var percent)
                yield return new Finding($"log-full-{name}", $"The log of the database {name} on {title} is almost full", string.Create(CultureInfo.InvariantCulture, $"{percent:0}% of {Text.Size(most * 1024)} is used, and it may not grow any more. When it is full, nothing can be written to the database. Back up the log, or let it grow. log_reuse_wait_desc in sys.databases says what holds it."));
            if (!isLog && limit > 0 && NumberOf(file, "kb") * 100.0 / limit is > FullPercent and var size)
                yield return new Finding($"size-{name}", $"The database {name} on {title} reaches the limit of the Express edition", string.Create(CultureInfo.InvariantCulture, $"It has {Text.Size(NumberOf(file, "kb") * 1024)}, {size:0}% of the {limit >> 20} GB that this free edition allows. Then nothing can be added any more. Delete old data, or move to another edition."));
        }
    }

    private static IEnumerable<Finding> Jobs(string title, SqlAnswer answer)
    {
        var jobs = answer.Of("jobs");
        // 0: failed. Without a day, it never ran.
        foreach (var job in jobs.Where(j => TextOf(j, "outcome") == "0" && NumberOf(j, "day") > 0))
            yield return new Finding($"job-{TextOf(job, "name")}", $"The job {TextOf(job, "name")} on {title} failed", string.Create(CultureInfo.InvariantCulture, $"Its last run, {NumberOf(job, "day"):0000-00-00} at {NumberOf(job, "time") / 100:00:00}, failed: {Text.OneLine(TextOf(job, "message"), 400)}"));
        var planned = jobs.Where(j => TextOf(j, "planned") == "1").Select(j => TextOf(j, "name")).ToList();
        // 4: it runs. The Express edition has no agent, and no row for it.
        if (planned.Count > 0 && answer.Of("agent") is [var agent, ..] && NumberOf(agent, "status") != 4)
            yield return new Finding("agent", $"The jobs of {title} do not run", $"SQL Server Agent is stopped, so nothing starts these jobs: {Text.OneLine(string.Join(", ", planned), 400)}. Backups are often among them. Start the service, and let it start by itself.", 10);
    }
}

/// <summary>What one instance of SQL Server does now, and how its databases are.</summary>
public sealed class SqlServerProbe(SqlServer server, IReadOnlyList<string> instances) : IProbe
{
    public const string CheckName = "sql_server";

    private static readonly Dictionary<string, string> Queries = new()
    {
        ["databases"] = "select d.name [database], d.state_desc state, d.recovery_model_desc recovery, d.log_reuse_wait_desc log_waits_for, (select sum(cast(f.size as bigint)) * 8 / 1024 from sys.master_files f where f.database_id = d.database_id and f.type = 0) data_mb, (select sum(cast(f.size as bigint)) * 8 / 1024 from sys.master_files f where f.database_id = d.database_id and f.type = 1) log_mb from sys.databases d order by d.name",
        ["queries"] = "select top 20 r.session_id session, r.blocking_session_id blocked_by, db_name(r.database_id) [database], r.status, r.wait_type, r.total_elapsed_time / 1000 seconds, s.login_name login, s.program_name program, left(replace(replace(t.text, char(13), ' '), char(10), ' '), 300) query from sys.dm_exec_requests r join sys.dm_exec_sessions s on s.session_id = r.session_id outer apply sys.dm_exec_sql_text(r.sql_handle) t where s.is_user_process = 1 and s.program_name <> 'Quibbon' order by r.total_elapsed_time desc",
        ["holders"] = "select s.session_id session, s.status, s.login_name login, s.program_name program, s.host_name [from], datediff(second, s.last_request_start_time, getdate()) seconds_since_its_last_query, s.open_transaction_count open_transactions from sys.dm_exec_sessions s where s.session_id in (select blocking_session_id from sys.dm_exec_requests where blocking_session_id > 0)",
        ["jobs"] = "select top 20 j.name job, h.step_name step, h.run_date day, h.run_time time, left(h.message, 400) message from msdb.dbo.sysjobhistory h join msdb.dbo.sysjobs j on j.job_id = h.job_id where h.run_status = 0 order by h.instance_id desc",
    };

    private static readonly (string Part, string Title)[] Order = [("databases", "Databases"), ("queries", "What runs now, the longest first"), ("holders", "Those that hold up others"), ("jobs", "The latest failed steps of jobs")];

    public string Name => CheckName;
    public string Description => "How the databases of SQL Server are, which queries run or wait for another one now, and the messages of jobs that failed.";
    public IReadOnlyList<Parameter> Parameters => [new("instance", "The instance of SQL Server", instances)];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var answer = await server.AskAsync(arguments["instance"], Queries, cancellation);
        var text = new StringBuilder();
        foreach (var (part, title) in Order)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{title}:");
            if (answer.NotAllowed.Contains(part)) text.AppendLine("Quibbon has no right to see this.");
            else if (!answer.Has(part)) text.AppendLine(CultureInfo.InvariantCulture, $"This could not be read. {answer.Failed.FirstOrDefault(f => f.StartsWith($"{part}:", StringComparison.Ordinal))}");
            else if (answer.Of(part).Count == 0) text.AppendLine("nothing");
            foreach (var row in answer.Of(part)) text.AppendLine(CultureInfo.InvariantCulture, $"- {string.Join(", ", (row as JsonObject ?? []).Where(c => c.Value is not null).OrderBy(c => c.Key == "query" || c.Key == "message").Select(c => $"{c.Key}: {Text.OneLine(c.Value!.ToString(), 400)}"))}");
            text.AppendLine();
        }

        return text.ToString();
    }
}
