using System.Text.Json.Nodes;
using System.Xml.Linq;
using Quibbon.Attacks;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Watches;

namespace Quibbon.Tests;

public sealed class SqlServerAndIisTests : IDisposable
{
    private const string Fine = """
        {"server":[{"edition":"2","version":"15","sees":"1"}],
         "databases":[{"id":"1","name":"master","state":"0","recovery":"3","hours":"9999","special":"0"},{"id":"5","name":"shop","state":"0","recovery":"1","hours":"9999","special":"0"},{"id":"6","name":"wiki","state":"0","recovery":"3","hours":"9999","special":"0"}],
         "backups":[{"name":"shop","data_hours":"12","log_hours":"1"},{"name":"wiki","data_hours":"12","log_hours":null}],
         "files":[{"name":"shop","type":"0","kb":"9900000","most_kb":"-8","endless":"1"},{"name":"shop","type":"1","kb":"1000","most_kb":"100000","endless":"0"}],
         "logs":[{"name":"shop","used_kb":"500"}],"blocked":[{"waiting":"0","seconds":"0"}],
         "jobs":[{"name":"night","outcome":"1","day":"20261227","time":"20000","message":"ok","planned":"1"}],"agent":[{"status":"4"}],"damaged":[]}
        """;
    private const string Config = """
        <configuration><system.applicationHost>
          <applicationPools><add name="DefaultAppPool" /><add name="Shop" /><add name="Old" autoStart="false" /><add name="Unused" /></applicationPools>
          <sites>
            <site name="Default Web Site" id="1"><application path="/" /></site>
            <site name="Shop" id="2"><application path="/" applicationPool="Shop" /><application path="/old" applicationPool="Old" /><logFile directory="D:\logs" /></site>
            <site name="Archive" id="3" serverAutoStart="false"><application path="/" /></site>
            <siteDefaults><logFile logFormat="W3C" directory="C:\logs" /></siteDefaults><applicationDefaults applicationPool="DefaultAppPool" />
          </sites></system.applicationHost></configuration>
        """;
    private const string Fields = "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) sc-status sc-substatus sc-win32-status time-taken";

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static List<Finding> Judge(Action<JsonNode> change, SqlServerSettings? settings = null)
    {
        var parts = JsonNode.Parse(Fine)!;
        change(parts);
        return [.. new SqlServerWatch("SHOP", settings ?? new SqlServerSettings(), new SqlServer(WindowsHealthTests.Answers("{}"))).Judge(new SqlAnswer(parts.AsObject().ToDictionary(p => p.Key, p => (IReadOnlyList<JsonNode>)[.. p.Value!.AsArray().Select(r => r!)]), [], [])).Findings];
    }

    private static List<string> Names(Action<JsonNode> change, SqlServerSettings? settings = null) => [.. Judge(change, settings).Select(f => f.Name)];

    [Test]
    public void A_healthy_SQL_Server_has_no_findings() => Assert.That(Names(_ => { }), Is.Empty);

    [Test]
    public void Old_and_missing_backups_are_found()
    {
        Assert.That(Names(p => p["backups"]![0]!["data_hours"] = "49"), Is.EqualTo(new[] { "backup-shop" }));
        Assert.That(Names(p => p["backups"]!.AsArray().RemoveAt(0)), Is.EqualTo(new[] { "backup-shop" }), "never");
        Assert.That(Names(p => p["backups"]!.AsArray().Clear()), Is.EqualTo(new[] { "no-backups" }), "one message, not one for each");
        Assert.That(Names(p => p["backups"]![0]!["log_hours"] = null), Is.EqualTo(new[] { "log-shop" }));
        Assert.That(Names(p => (p["backups"]![0]!["data_hours"], p["databases"]![1]!["hours"]) = ("49", "3")), Is.Empty, "a new database");
        Assert.That(Names(p => (p["backups"]![0]!["data_hours"], p["databases"]![1]!["special"]) = ("49", "1")), Is.Empty, "another server makes the backup");
        Assert.That(Names(p => p["backups"]!.AsArray().Clear(), new SqlServerSettings { BackupHours = 0 }), Is.Empty);
        Assert.That(Names(p => p["backups"]![0]!["data_hours"] = "49", new SqlServerSettings { IgnoreDatabases = ["SHOP"] }), Is.Empty);
    }

    [Test]
    public void Databases_queries_and_jobs_that_need_help_are_found()
    {
        var suspect = Judge(p => (p["databases"]![1]!["state"], p["databases"]![1]!["state_desc"]) = ("4", "SUSPECT")).Single();
        Assert.That(suspect.Title + suspect.Details, Does.Contain("shop on SQL Server SHOP is not online").And.Contain("SUSPECT"));
        Assert.That(Names(p => p["databases"]![1]!["state"] = "1"), Is.Empty, "it waits for the backups of another server");
        Assert.That(Names(p => p["logs"]![0]!["used_kb"] = "95000"), Is.EqualTo(new[] { "log-full-shop" }));
        Assert.That(Names(p => p["server"]![0]!["edition"] = "4"), Is.EqualTo(new[] { "size-shop" }));
        Assert.That(Names(p => (p["server"]![0]!["edition"], p["server"]![0]!["version"]) = ("4", "17")), Is.Empty);
        Assert.That(Names(p => p["blocked"]![0]!["seconds"] = "300"), Is.EqualTo(new[] { "blocked" }));
        Assert.That(Names(p => p["damaged"]!.AsArray().Add(new JsonObject { ["name"] = "shop", ["pages"] = "2" })), Is.EqualTo(new[] { "damaged-shop" }));
        Assert.That(Judge(p => p["jobs"]![0]!["outcome"] = "0").Single().Details, Does.Contain("2026-12-27 at 02:00"));
        Assert.That(Names(p => p["agent"]![0]!["status"] = "1"), Is.EqualTo(new[] { "agent" }));
        Assert.That(Names(p => p["server"]![0]!["sees"] = "0"), Is.EqualTo(new[] { "not-allowed" }));
    }

    [Test]
    public async Task A_refused_login_tells_what_to_do()
    {
        var reading = await new SqlServerWatch(SqlServer.Default, new SqlServerSettings(), new SqlServer(WindowsHealthTests.Answers("""{"login":18456,"parts":{},"refused":{}}"""))).ReadAsync(default);
        Assert.That(reading.Findings.Single().ByRules!.Steps[0].Command, Does.Contain(@"GRANT VIEW SERVER STATE TO [NT AUTHORITY\SYSTEM]"));
        Assert.ThrowsAsync<ProcessFailedException>(() => new SqlServerWatch("X", new SqlServerSettings(), new SqlServer(WindowsHealthTests.Answers("""{"login":17142,"parts":{},"refused":{}}"""))).ReadAsync(default));
    }

    /// <summary>The queries themselves. Set QUIBBON_TEST_SQL to an instance that is only for tests, such as <c>(localdb)\quibbontest</c>.</summary>
    [Test]
    public async Task A_real_SQL_Server_answers()
    {
        if (Environment.GetEnvironmentVariable("QUIBBON_TEST_SQL") is not { Length: > 0 } instance)
        {
            Assert.Ignore("There is no SQL Server for tests.");
            return;
        }

        var server = new SqlServer(new WindowsShell(new ProcessRunner()));
        var (watch, probe) = (new SqlServerWatch(instance, new SqlServerSettings { BlockedSeconds = 1 }, server).ReadAsync(default), new SqlServerProbe(server, [instance]).RunAsync(Arguments.Check([new("instance", "", [instance])], new Dictionary<string, string> { ["instance"] = instance }), default));
        foreach (var finding in (await watch).Findings) TestContext.Out.WriteLine($"{finding.Name}: {finding.Title}. {finding.Details}");
        foreach (var line in (await watch).Lines) TestContext.Out.WriteLine(line);
        TestContext.Out.WriteLine(await probe);
        Assert.That(string.Join('\n', (await watch).Lines), Does.Contain("databases online").And.Not.Contain("did not answer everything"));
    }

    [Test]
    public async Task Pools_and_websites_that_stopped_are_found()
    {
        string pools = "Started", site = "Started";
        var runner = new FakeRunner((_, arguments) => new ProcessResult(0, arguments[1] == "apppool"
            ? $"""<?xml version="1.0" encoding="UTF-8"?><appcmd><APPPOOL APPPOOL.NAME="DefaultAppPool" PipelineMode="Integrated" RuntimeVersion="v4.0" state="Started" /><APPPOOL APPPOOL.NAME="Shop" state="{pools}" /><APPPOOL APPPOOL.NAME="Old" state="Stopped" /><APPPOOL APPPOOL.NAME="Unused" state="Stopped" /></appcmd>"""
            : $"""<appcmd><SITE SITE.NAME="Default Web Site" SITE.ID="1" bindings="http/*:80:" state="{site}" /><SITE SITE.NAME="Shop" SITE.ID="2" state="Started" /><SITE SITE.NAME="Archive" SITE.ID="3" state="Stopped" /></appcmd>""", ""));
        var watch = new IisWatch(runner, () => XDocument.Parse(Config));
        var reading = await watch.ReadAsync(default);
        Assert.That(reading.Findings, Is.Empty, "what a person switched off is fine");
        Assert.That(reading.Lines.Single(), Is.EqualTo("IIS: 2 of 3 websites and 2 of 4 application pools run"));
        (pools, site) = ("Stopped", "Stopped");
        Assert.That((await watch.ReadAsync(default)).Findings.Select(f => f.Name), Is.EqualTo(new[] { "pool-Shop", "site-Default Web Site" }));
    }

    [Test]
    public void The_logs_of_IIS_are_found() =>
        Assert.That(Iis.Sites(XDocument.Parse(Config)).Select(s => s.LogFolder), Is.EqualTo(new[] { Path.Combine(@"C:\logs", "W3SVC1"), Path.Combine(@"D:\logs", "W3SVC2"), Path.Combine(@"C:\logs", "W3SVC3") }));

    [Test]
    public void The_log_of_IIS_is_read_like_the_others()
    {
        var (old, yesterday, today) = (_folder.File("u_ex261224.log", $"{Fields}\n2026-12-24 10:00:00 10.0.0.1 GET /older - 80 - 203.0.113.1 - - 200 0 0 1\n"),
            _folder.File("u_ex261226.log", $"#Software: Microsoft Internet Information Services 10.0\r\n{Fields}\r\n2026-12-26 23:59:59 10.0.0.1 GET /.env a=\"1 443 - 203.0.113.9 Mozilla/5.0+(X11) - 404 2 2 31\r\nhalf a line\r\n"),
            _folder.File("u_ex261227.log", $"{Fields}\r\n2026-12-27 00:00:01 10.0.0.1 POST /login - 443 CORP\\bob 2001:db8::1 curl/8 https://a.example/ 500 19 0 7\r\n#Fields: date time c-ip cs-method cs-uri-stem sc-status sc-bytes\r\n2026-12-27 00:00:02 203.0.113.9 GET / 200 512\r\n"));
        foreach (var (file, day) in new[] { (old, 24), (yesterday, 26), (today, 27) }) File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, day, 12, 0, 0, DateTimeKind.Utc));
        var lines = LogReader.ReadFiles(Path.Combine(_folder.Path, "u_ex*.log"));
        var requests = lines.Select(l => WebLog.Read(l, TimeZoneInfo.Local)).ToList();
        Assert.That(requests, Has.Count.EqualTo(3).And.None.Null);
        Assert.That(requests[0], Is.EqualTo(new Request(new DateTimeOffset(2026, 12, 26, 23, 59, 59, TimeSpan.Zero), "203.0.113.9", "GET", "/.env?a=\\\"1", 404, "Mozilla/5.0 (X11)")));
        Assert.That(requests[1], Is.EqualTo(new Request(new DateTimeOffset(2026, 12, 27, 0, 0, 1, TimeSpan.Zero), "2001:db8::1", "POST", "/login", 500, "curl/8")));
        Assert.That(requests[2]!.Size, Is.EqualTo(512));
        Assert.That(lines[1], Does.EndWith(" substatus=19 ms=7"));
        Assert.That(TopClientsProbe.Count(lines, new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero)), Does.Contain("203.0.113.9: 2 requests"));
        Assert.That(LogReader.ReadFiles(Path.Combine(_folder.Path, "missing", "*.log")), Is.Empty);
    }
}
