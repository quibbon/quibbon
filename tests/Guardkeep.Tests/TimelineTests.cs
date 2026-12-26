using System.Text.Json.Nodes;
using Guardkeep.History;
using Guardkeep.Platform;
using Guardkeep.Probes;

namespace Guardkeep.Tests;

public class TimelineTests
{
    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private DateTimeOffset Now => _clock.GetUtcNow();

    private ServerEvent Event(string title, double minutesAgo = 0, EventKind kind = EventKind.Service) => new(Now.AddMinutes(-minutesAgo), kind, title);

    private Timeline NewTimeline(params IEventSource[] sources) => new(sources, _folder.Path, _clock);

    private sealed class Counter(Func<string?, Look> look) : IEventSource
    {
        public string Name => "counter";
        public Task<Look> LookAsync(string? before, CancellationToken cancellation) => Task.FromResult(look(before));
    }

    [Test]
    public async Task The_same_again_is_counted_and_old_events_go_away()
    {
        using var timeline = NewTimeline();
        for (var minute = 30; minute > 0; minute--) timeline.Add([Event("Service shop failed (exit-code)", minute)]);
        timeline.Add([Event("Service shop failed (exit-code)", 300), Event("The server started", 60 * 24 * 40, EventKind.Start)]);

        var all = await timeline.ReadAsync(fresh: false, default);
        Assert.That(all.Select(e => e.Times), Is.EqualTo(new[] { 1, 30 }));
        Assert.That(all[1].At, Is.EqualTo(Now.AddMinutes(-30)));
        Assert.That(all[1].LastAt, Is.EqualTo(Now.AddMinutes(-1)));

        using var again = NewTimeline();
        var read = await again.ReadAsync(fresh: false, default);
        Assert.That(read.Select(e => (e.Title, e.At, e.LastAt, e.Times)), Is.EqualTo(all.Select(e => (e.Title, e.At, e.LastAt, e.Times))));
    }

    [Test]
    public async Task One_upgrade_is_one_event()
    {
        using var timeline = NewTimeline();
        timeline.Add([Timeline.ListOf(EventKind.Update, Now.AddMinutes(-9), Now.AddMinutes(-9), ["nginx 1 → 2"])]);
        Assert.That((await timeline.ReadAsync(false, default)).Single().Title, Is.EqualTo("Package nginx 1 → 2"));
        timeline.Add([Timeline.ListOf(EventKind.Update, Now.AddMinutes(-3), Now.AddMinutes(-3), ["libc 1 → 2"]), Timeline.ListOf(EventKind.Settings, Now, Now, ["/etc/hosts was changed"])]);

        var all = await timeline.ReadAsync(false, default);
        Assert.That(all.Select(e => e.Title), Is.EqualTo(new[] { "2 packages were updated, installed or removed", "File /etc/hosts was changed" }));
        Assert.That(all[0].Items, Is.EqualTo(new[] { "nginx 1 → 2", "libc 1 → 2" }));
    }

    [Test]
    public async Task A_source_that_cannot_be_read_loses_nothing()
    {
        var isAway = false;
        var seen = new List<string?>();
        var problems = new List<string>();
        using var timeline = new Timeline([new Counter(before =>
        {
            if (isAway) throw new ProcessFailedException("away");
            seen.Add(before);
            return new Look($"{seen.Count}", []);
        })], _folder.Path, _clock, problems.Add);

        await timeline.LookAsync(default);
        // Not twice at the same moment.
        await timeline.LookAsync(default);
        for (var i = 0; i < 3; i++)
        {
            isAway = i < 2;
            _clock.Now += TimeSpan.FromMinutes(1);
            await timeline.LookAsync(default);
        }

        Assert.That(seen, Is.EqualTo(new[] { null, "1" }));
        Assert.That(problems, Is.EqualTo(new[] { "counter: away" }));
        using var restarted = NewTimeline(new Counter(before => new Look(before + "!", [])));
        await restarted.LookAsync(default);
        Assert.That(File.ReadAllText(Path.Combine(_folder.Path, "timeline-counter.json")), Is.EqualTo("2!"));
    }

    [Test]
    public async Task Packages_come_from_the_log_each_once_and_also_from_before()
    {
        var log = Path.Combine(_folder.Path, "dpkg.log");
        string Line(double minutesAgo, string what) => $"{TimeZoneInfo.ConvertTime(Now.AddMinutes(-minutesAgo), _clock.LocalTimeZone):yyyy-MM-dd HH:mm:ss} {what}\n";
        void Write(string text)
        {
            File.AppendAllText(log, text);
            File.SetLastWriteTimeUtc(log, Now.UtcDateTime);
        }

        File.WriteAllText(log + ".1", Line(60 * 24 * 20, "upgrade old:amd64 1 2") + Line(60 * 24, "remove telnet:amd64 1 <none>"));
        File.SetLastWriteTimeUtc(log + ".1", Now.AddDays(-1).UtcDateTime);
        Write(Line(5, "startup packages configure") + Line(5, "upgrade nginx:amd64 1.24.0-1 1.24.0-2") + Line(4, "status installed nginx:amd64 1.24.0-2") + Line(0, "install shop:all <none> 3"));

        var source = new PackageSource(log, _clock);
        var first = await source.LookAsync(null, default);
        Assert.That(first.Events.Select(e => e.Title), Is.EqualTo(new[] { "Package telnet removed", "Package nginx 1.24.0-1 → 1.24.0-2" }));
        _clock.Now += TimeSpan.FromMinutes(1);
        var second = await source.LookAsync(first.State, default);
        Assert.That(second.Events.Select(e => e.Title), Is.EqualTo(new[] { "Package shop 3 installed" }));
        Assert.That(await source.LookAsync(second.State, default), Has.Property("State").EqualTo(second.State).And.Property("Events").Empty);
    }

    [Test]
    public void Updates_of_Windows_are_read()
    {
        const string output = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventID>19</EventID><TimeCreated SystemTime='2026-12-26T07:14:47.6578910Z'/><EventRecordID>184905</EventRecordID></System><EventData><Data Name='updateTitle'>2026-12 Cumulative Update (KB1)</Data><Data Name='updateGuid'>{5}</Data></EventData></Event>";
        Assert.That(WindowsUpdateSource.Read(output + output).First(), Is.EqualTo((184905L, new DateTimeOffset(2026, 12, 26, 7, 14, 47, TimeSpan.Zero).AddTicks(6578910), "2026-12 Cumulative Update (KB1)")));
        Assert.That(WindowsUpdateSource.Read("").ToList(), Is.Empty);
        Assert.That(() => WindowsUpdateSource.Read("<Event").ToList(), Throws.TypeOf<ProcessFailedException>());
    }

    private static string Unit(string name, string active, long since, string state = "enabled", string type = "simple", string result = "success", string sub = "running") =>
        $"Id={name}.service\nType={type}\nUnitFileState={state}\nActiveState={active}\nSubState={sub}\nResult={result}\nActiveEnterTimestampMonotonic={since}\nInactiveEnterTimestampMonotonic={since}";

    [Test]
    public async Task Services_that_start_stop_and_fail_are_seen_with_their_time()
    {
        const long minute = 60_000_000;
        var (units, boot) = ("", "a");
        var runner = new FakeRunner((_, _) => new ProcessResult(0, units, ""));
        var source = new ServiceSource(runner, new Settings { Monitor = { Services = ["watched"] } }, _clock, () => boot, () => 100 * minute);
        async Task<Look> LookAsync(string? before, params string[] now)
        {
            units = string.Join("\n\n", now);
            return await source.LookAsync(before, default);
        }

        var first = await LookAsync(null, Unit("nginx", "active", 5 * minute), Unit("shop", "active", 6 * minute), Unit("packagekit", "active", 7 * minute, "static"), Unit("watched", "inactive", 0, "disabled"));
        Assert.That(first.Events, Is.Empty);
        var second = await LookAsync(first.State, Unit("nginx", "active", 90 * minute), Unit("shop", "failed", 95 * minute, result: "oom-kill"), Unit("packagekit", "active", 99 * minute, "static"), Unit("job", "active", 98 * minute, type: "oneshot"), Unit("watched", "active", 97 * minute, "disabled"));
        Assert.That(second.Events.Select(e => (e.Title, (Now - e.At).TotalMinutes)), Is.EquivalentTo(new[] { ("Service nginx was started again", 10.0), ("Service shop failed (oom-kill)", 5.0), ("Service watched was started", 3.0) }));

        // One that is on its way is not judged yet.
        var third = await LookAsync(second.State, Unit("nginx", "deactivating", 0, sub: "stop-sigterm"), Unit("shop", "failed", 95 * minute), Unit("watched", "active", 97 * minute, "disabled"));
        Assert.That(third.Events, Is.Empty);
        Assert.That((await LookAsync(third.State, Unit("nginx", "activating", 99 * minute, sub: "auto-restart", result: "exit-code"), Unit("watched", "active", 97 * minute, "disabled"))).Events.Single().Title, Is.EqualTo("Service nginx failed (exit-code)"));

        // After a start of the server, everything has started.
        boot = "b";
        Assert.That((await LookAsync(third.State, Unit("nginx", "active", 2 * minute), Unit("shop", "active", 2 * minute))).Events, Is.Empty);
    }

    [Test]
    public void Many_of_the_same_are_one_event()
    {
        var all = Timeline.Group(EventKind.Container, Enumerable.Range(1, 5).Select(i => (Now.AddSeconds(i), $"c{i}", "was started again")).Append((Now, "shop", "was removed"))).ToList();
        Assert.That(all.Select(e => e.Title), Is.EquivalentTo(new[] { "5 containers were started again", "Container shop was removed" }));
        Assert.That(all.Single(e => e.Items.Count > 0).Items, Has.Count.EqualTo(5));
    }

    private JsonNode Container(string id, string image = "sha256:1", string name = "shop:latest", bool runs = true, double startedMinutesAgo = 100, long restarts = 0, string password = "one", int exitCode = 0) => new JsonObject
    {
        ["Id"] = id, ["Created"] = Now.AddMinutes(-startedMinutesAgo).ToString("O"), ["Image"] = image, ["RestartCount"] = restarts,
        ["Config"] = new JsonObject { ["Image"] = name, ["Env"] = new JsonArray($"DB_PASSWORD={password}", "LANG=C") },
        ["State"] = new JsonObject { ["Running"] = runs, ["StartedAt"] = Now.AddMinutes(-startedMinutesAgo).ToString("O"), ["FinishedAt"] = Now.AddMinutes(-1).ToString("O"), ["ExitCode"] = exitCode },
    };

    private IEnumerable<string> Changes(JsonNode? before, JsonNode? now, double serverMinutesAgo = 10_000)
    {
        static Dictionary<string, ContainerSource.Seen> Of(JsonNode? c) => c is null ? [] : new() { ["shop"] = ContainerSource.Read(c) };
        return ContainerSource.Compare(Of(before), Of(now), now is null ? [] : new Dictionary<string, JsonNode> { ["shop"] = now }, Now, Now.AddMinutes(-serverMinutesAgo)).Select(c => c.What);
    }

    [Test]
    public void Containers_tell_what_is_different_but_no_secret()
    {
        var before = Container("a");
        Assert.That(Changes(before, Container("a")), Is.Empty);
        Assert.That(Changes(null, before), Is.EqualTo(new[] { "was created, from the image shop:latest" }));
        Assert.That(Changes(before, null), Is.EqualTo(new[] { "was removed" }));
        Assert.That(Changes(before, Container("b", image: "sha256:2", password: "two")), Is.EqualTo(new[] { "was created again, from another build of the image shop:latest, with other values in its environment (DB_PASSWORD)" }));
        Assert.That(Changes(before, Container("b", image: "sha256:2", name: "shop:2")), Is.EqualTo(new[] { "was created again, from the image shop:2 instead of shop:latest" }));
        Assert.That(Changes(before, Container("a", runs: false, exitCode: 137)), Is.EqualTo(new[] { "stopped with exit code 137" }));
        Assert.That(Changes(before, Container("a", startedMinutesAgo: 5)), Is.EqualTo(new[] { "was started again" }));
        Assert.That(Changes(before, Container("a", startedMinutesAgo: 5, restarts: 1)), Is.EqualTo(new[] { "ended by itself, and Docker started it again" }));
        Assert.That(Changes(before, Container("a", startedMinutesAgo: 5), serverMinutesAgo: 6), Is.Empty);
        Assert.That(System.Text.Json.JsonSerializer.Serialize(ContainerSource.Read(Container("a", password: "hunter22"))), Does.Contain("DB_PASSWORD").And.Not.Contain("hunter22"));
    }

    [Test]
    public async Task Edited_new_and_removed_files_are_seen_but_not_touched_ones()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder.Path, "etc", "shop")).FullName;
        var single = Path.Combine(_folder.Path, "compose.yaml");
        string In(string name) => Path.Combine(folder, name);
        foreach (var name in new[] { "a.conf", "b.conf", "c.conf", "cache.db" }) File.WriteAllText(In(name), "one");
        _clock.Now = DateTimeOffset.UtcNow.AddMinutes(1);
        var source = new FileSource([Path.Combine(_folder.Path, "etc"), Path.Combine(_folder.Path, "missing")], ["*cache.db"], _clock, _ => Task.FromResult<IReadOnlyList<string>>([single]));

        var first = await source.LookAsync(null, default);
        Assert.That(first.Events, Is.Empty);
        Assert.That(first.State, Does.Not.Contain("cache.db"));

        File.WriteAllText(In("a.conf"), "two");
        File.SetLastWriteTimeUtc(In("b.conf"), DateTime.UtcNow.AddSeconds(-30));
        File.Delete(In("c.conf"));
        File.WriteAllText(In("d.conf"), "new");
        File.WriteAllText(In("d.conf~"), "a copy of an editor");
        File.WriteAllText(In("cache.db"), "two");
        // This one was there before, only Guardkeep did not know of it.
        File.WriteAllText(single, "services:");
        var second = await source.LookAsync(first.State, default);
        Assert.That(second.Events.Select(e => e.Title), Is.EquivalentTo(new[] { $"File {In("a.conf")} was changed", $"File {In("d.conf")} is new", $"File {In("c.conf")} was removed" }));

        File.WriteAllText(single, "services: {}");
        Assert.That((await source.LookAsync(second.State, default)).Events.Single().Title, Is.EqualTo($"File {single} was changed"));
    }

    [Test, Platform(Exclude = "Win")]
    public async Task A_link_counts_by_where_it_leads()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder.Path, "sites")).FullName;
        var link = Path.Combine(folder, "shop");
        // In a circle.
        Directory.CreateSymbolicLink(Path.Combine(folder, "loop"), folder);
        File.CreateSymbolicLink(link, "/nowhere/one");
        var source = new FileSource([folder], [], _clock);
        var first = await source.LookAsync(null, default);
        File.Delete(link);
        File.CreateSymbolicLink(link, "/nowhere/two");
        var second = await source.LookAsync(first.State, default);
        Assert.That(second.Events.Single().Title, Is.EqualTo($"File {link} was changed"));
        File.Delete(link);
        Assert.That((await source.LookAsync(second.State, default)).Events.Single().Title, Is.EqualTo($"File {link} was removed"));
    }

    [Test]
    public void The_AI_gets_the_latest_changes_with_their_distance()
    {
        Assert.That(RecentChangesProbe.Describe([], Now), Does.Contain("no change"));
        var all = Enumerable.Range(1, 30).Select(i => Event($"Service s{i} was started again", 60 * i)).Append(Timeline.ListOf(EventKind.Update, Now.AddMinutes(-3), Now.AddMinutes(-2), ["postgresql 16 → 17", "libpq 16 → 17"])).Append(Event("The server started", 60 * 24 * 9, EventKind.Start)).ToList();
        var text = RecentChangesProbe.Describe(all, Now).TrimEnd();
        Assert.That(text, Does.Contain("11 earlier ones").And.Not.Contain("The server started").And.Contain("(2 hours ago): Service s2 "));
        Assert.That(text, Does.EndWith("(2 minutes ago): 2 packages were updated, installed or removed: postgresql 16 → 17, libpq 16 → 17"));
    }

    [Test]
    public void Problems_that_a_change_can_cause_start_with_the_changes()
    {
        var settings = new Settings { Monitor = { Services = ["nginx"] } };
        bool Has(string key) => new FirstChecks(settings).For(key).Any(c => c.Check == RecentChangesProbe.CheckName);
        Assert.That(new[] { "service:nginx", "website-down:shop", "disk:/", "cpu", "watch:failed:shop.service", "watch:kit:db:connections" }.All(Has), Is.True);
        Assert.That(new[] { "attack:login:8.8.4.4", "watch:updates", "watch:certificate:shop" }.Any(Has), Is.False);
        settings.Monitor.Changes.Enabled = false;
        Assert.That(Has("service:nginx"), Is.False);
    }
}
