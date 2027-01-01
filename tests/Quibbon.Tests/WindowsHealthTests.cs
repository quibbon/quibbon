using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Watches;

namespace Quibbon.Tests;

public sealed class WindowsHealthTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly FakeClock _clock = new();

    public void Dispose() => _folder.Dispose();

    internal static WindowsShell Answers(string json) => new(new FakeRunner((_, _) => new ProcessResult(0, json, "")));

    [Test]
    public async Task A_security_update_of_Windows_may_wait_for_some_days()
    {
        WindowsUpdatesWatch New() => new(new SystemSettings(), new WindowsUpdates(Answers("""{"updates":[{"id":"a-1","title":"2026-12 Cumulative Update (KB5000001)"}]}""")), Path.Combine(_folder.Path, "updates.json"), _clock);
        Assert.That((await New().ReadAsync(default)).Findings, Is.Empty);
        _clock.Now = _clock.Now.AddDays(3.1);
        Assert.That((await New().ReadAsync(default)).Findings.Single().Details, Does.Contain("KB5000001"));
    }

    [Test]
    public async Task A_reboot_is_needed_since_the_first_reason()
    {
        IReadOnlyList<string> why = ["an update of Windows"];
        WindowsRebootWatch New() => new(new SystemSettings(), Path.Combine(_folder.Path, "reboot.json"), _clock, () => why);
        Assert.That((await New().ReadAsync(default)).Findings, Is.Empty);
        _clock.Now = _clock.Now.AddDays(1.1);
        why = ["an update of Windows", "a changed part of Windows"];
        Assert.That((await New().ReadAsync(default)).Findings.Single().Details, Does.Contain("since 1.1 days, because of an update of Windows and a changed part"));
        why = [];
        Assert.That((await New().ReadAsync(default)).Lines, Is.Empty);
        why = ["an update of Windows"];
        Assert.That((await New().ReadAsync(default)).Findings, Is.Empty, "it starts again after a reboot");
    }

    [Test]
    public async Task Services_and_tasks_that_failed_are_told_without_those_that_always_do()
    {
        // 2147942402 is 0x80070002; 267011 is 0x41303, "has not run yet".
        const string Answer = """
            {"services":[{"name":"Shop","title":"The shop","code":1067,"own":0},{"name":"Mine","title":"Mine","code":1066,"own":42},{"name":"Later","title":"Later","code":1077,"own":0},{"name":"MapsBroker","title":"Maps","code":50,"own":0},{"name":"Known","title":"Known","code":1,"own":0}],
             "tasks":[{"name":"\\Backup\\Night","code":2147942402,"at":"2026-12-23T02:00:00Z"},{"name":"\\Never","code":267011,"at":"1999-11-30T00:00:00Z"},{"name":"\\OneDrive Per-Machine Standalone Update Task","code":1,"at":"2026-12-23T02:00:00Z"}]}
            """;
        var settings = new Settings();
        settings.Monitor.Services = ["known"];
        var failures = new WindowsFailures(Answers(Answer));
        var reading = await new WindowsFailuresWatch(settings, failures).ReadAsync(default);
        Assert.That(reading.Findings.Select(f => f.Name), Is.EqualTo(new[] { "Shop", "Mine", @"task:\Backup\Night" }));
        Assert.That(reading.Findings[1].Details, Does.Contain("code 42"));
        Assert.That(reading.Findings[2].Title + reading.Findings[2].Details, Does.Contain(@"Backup\Night failed").And.Contain("0x80070002").And.Contain(@"task:\\Backup\\Night"));
        Assert.ThrowsAsync<RejectedException>(() => WindowsFailedProbe.RequireFailedAsync(failures, "Later", default));
    }

    [Test]
    public void The_clock_is_read_in_every_language()
    {
        Assert.That(WindowsResourcesWatch.IsNotSynchronized("Leap Indicator: 3(not synchronized)\nStratum: 0"), Is.True);
        Assert.That(WindowsResourcesWatch.IsNotSynchronized("Sprungindikator: 0(keine Warnung)\nStratum: 3"), Is.False);
    }

    [Test]
    public void A_disk_on_Windows_warns_before_it_fails()
    {
        var reading = WindowsDiskHealthWatch.Read(JsonNode.Parse("""
            {"disks":[{"name":"Good","number":"0","health":0,"status":[2],"wear":3,"errors":0},{"name":"Virtual","number":"1","health":5,"status":[],"wear":null,"errors":null},{"name":"Old","number":"2","health":1,"status":[5],"wear":97,"errors":4}],
             "volumes":[{"name":"Mirror","health":1},{"name":"Fine","health":0}]}
            """)!);
        Assert.That(reading.Findings.Select(f => f.Name), Is.EqualTo(new[] { "2", "volume-Mirror" }));
        Assert.That(reading.Findings[0].Details, Does.Contain("predicts its own failure").And.Contain("97%").And.Contain("4 errors"));
        Assert.That(reading.Lines[1], Does.EndWith("good"));
    }

    [Test]
    public void A_firewall_that_is_off_blocks_nobody()
    {
        Assert.That(new WindowsFirewall(new FakeRunner(), () => ["public"]).Problem, Does.Contain("switched off for public networks"));
        Assert.That(new WindowsFirewall(new FakeRunner(), () => []).Problem, Is.Null);
    }

    /// <summary>The questions themselves, to the Windows that runs the tests. They only read.</summary>
    [Test]
    [Platform("Win")]
    public async Task This_Windows_answers()
    {
        var (runner, settings) = (new ProcessRunner(), new Settings());
        var shell = new WindowsShell(runner);
        var (failed, disks, resources, events) = (new WindowsFailuresWatch(settings, new WindowsFailures(shell)).ReadAsync(default), new WindowsDiskHealthWatch(shell).ReadAsync(default),
            new WindowsResourcesWatch(new SystemSettings(), runner).ReadAsync(default), WindowsEvents.OfServiceAsync(shell, "W32Time", default));
        await Task.WhenAll(failed, disks, resources, events);
        foreach (var line in (string[])[.. (await failed).Lines, .. (await disks).Lines, .. (await resources).Lines, await events, .. WindowsRebootWatch.Reasons(), .. WindowsFirewall.SwitchedOff()]) TestContext.Out.WriteLine(line);
        Assert.That((await resources).Lines[0], Does.StartWith("Promised memory: "));
        Assert.That(await events, Does.StartWith("Event log of the last 7 days:"));
    }

    [Test]
    [Platform("Win")]
    public void A_mistake_in_a_question_is_told() =>
        Assert.That(Assert.ThrowsAsync<ProcessFailedException>(() => new WindowsShell(new ProcessRunner()).AskAsync("throw 'Ä is wrong'", TimeSpan.FromSeconds(30), default))!.Message, Does.Contain("Ä is wrong"));
}
