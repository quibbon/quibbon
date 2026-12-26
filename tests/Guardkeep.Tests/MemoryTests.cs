using Guardkeep.Actions;
using Guardkeep.Incidents;
using Guardkeep.Llm;
using Guardkeep.Probes;
using Guardkeep.Rules;

namespace Guardkeep.Tests;

public class MemoryTests
{
    private const string Restart = """{"step":"diagnosis","check":"none","summary":"nginx stopped","cause":"out of memory","severity":"high","actions":[{"action":"restart_service","reason":"start it","arguments":[{"name":"service","value":"nginx"}]}]}""";
    private const string Key = "service:nginx", Title = "Service nginx is stopped";

    private readonly FakeClock _clock = new();
    private readonly HarnessSettings _settings = new() { DryRun = false };
    private FakeServices _services = null!;
    private FakeNotifier _notifier = null!;
    private TempFolder _folder = null!;
    private IncidentStore _store = null!;
    private Memory _memory = null!;

    private Memory NewMemory() => new(new JsonMemoryStore(FilePath, new MemorySettings()), new MemorySettings());

    private string FilePath => Path.Combine(_folder.Path, "memory.json");

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _store = new IncidentStore(Path.Combine(_folder.Path, "incidents.json"));
        _memory = NewMemory();
        (_services, _notifier) = (new FakeServices(), new FakeNotifier());
        _settings.Modes.Clear();
        _settings.DryRun = false;
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private IncidentDesk Desk(ILanguageModel model)
    {
        var harness = new Harness([new RestartServiceAction(new Settings { Monitor = { Services = ["nginx"] } }, _services)], _settings, new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock), _clock);
        return new IncidentDesk(_store, new ProbeCatalog([]), new FirstChecks(new Settings()), harness, model, new LlmSettings { MaxInvestigationsPerHour = 100 }, [_notifier], _clock, memory: _memory);
    }

    private readonly RuleEngine _rules = new(new MonitorSettings());

    private Incident Open(IncidentDesk desk, string key = Key, bool mayActAlone = false)
    {
        desk.Apply(new RuleChanges([new Problem(key, Title, "It is not running.") { MayActAlone = mayActAlone }], []), _rules);
        return _store.FindOpen(key)!;
    }

    private void Close(IncidentDesk desk, string key = Key) => desk.Apply(new RuleChanges([], [key]), _rules);

    private async Task FixOnce(IncidentDesk desk)
    {
        var id = Open(desk).Id;
        await desk.InvestigateAsync(id, default);
        await desk.ApproveAsync(id, _store.Find(id)!.Proposals.Last(p => p.State == ProposalState.Pending).Id, "ale", default);
        _clock.Now += TimeSpan.FromSeconds(30);
        Close(desk);
        _clock.Now += TimeSpan.FromDays(1);
    }

    [Test]
    public async Task What_helped_is_told_to_the_model_the_next_time_as_data()
    {
        var model = new ScriptedModel(Restart, Restart);
        var desk = Desk(model);
        await FixOnce(desk);
        Assert.That(_store.All.Single().Proposals.Single().Helped, Is.True);

        var again = Open(desk);
        await desk.InvestigateAsync(again.Id, default);

        Assert.That(model.Requests[0].Prompt, Does.Not.Contain(Memory.LessonsTitle));
        Assert.That(model.Requests[1].Prompt, Does.Contain($"{Memory.LessonsTitle}{Environment.NewLine}<DATA {again.Boundary}>\nThis problem was here 1 time before").And.Contain("restart_service(service=nginx): the problem was gone after it 1 time").And.Contain("out of memory"));
    }

    [Test]
    public async Task What_did_not_help_is_remembered_too()
    {
        var desk = Desk(new ScriptedModel(Restart));
        Open(desk);
        var rules = new RuleEngine(new MonitorSettings());
        rules.Restore([Key]);
        var id = _store.FindOpen(Key)!.Id;
        await desk.InvestigateAsync(id, default);
        await desk.ApproveAsync(id, _store.Find(id)!.Proposals.Single().Id, "ale", default);
        _clock.Now += TimeSpan.FromMinutes(4);
        desk.Apply(new RuleChanges([], []), rules);
        Assert.That(_store.Find(id)!.Proposals.Single().Helped, Is.False);

        // Somebody repairs it an hour later.
        _clock.Now += TimeSpan.FromHours(1);
        Close(desk);
        Assert.That(_memory.Lessons.Single(), Has.Property("Unaided").EqualTo(1));
        Assert.That(_memory.Lessons.Single().Fixes.Single(), Has.Property("Failed").EqualTo(1).And.Property("Helped").EqualTo(0));
        Assert.That(_memory.LastFixes(Key), Is.Empty);
    }

    [Test]
    public async Task Without_an_answer_of_the_model_the_last_fix_is_offered_but_never_runs_by_itself()
    {
        var desk = Desk(new ScriptedModel(Restart));
        await FixOnce(desk);
        _settings.Modes["restart_service"] = "auto";
        _notifier.Sent.Clear();

        // The script has no more answers, as when the LLM fails.
        var id = Open(desk, mayActAlone: true).Id;
        await desk.InvestigateAsync(id, default);

        var offered = _store.Find(id)!;
        Assert.That(offered.State, Is.EqualTo(IncidentState.WaitingForApproval));
        Assert.That(offered.Proposals.Single(), Has.Property("IsRemembered").True.And.Property("State").EqualTo(ProposalState.Pending));
        Assert.That(_services.Restarted, Has.Count.EqualTo(1), "only the first time, which was approved");
        Assert.That(_notifier.Sent.Last(), Is.EqualTo(("Waiting for your approval", true)));

        // It is not offered again after it was declined.
        desk.Decline(id, offered.Proposals.Single().Id, "ale");
        desk.Say(id, "Look again");
        await desk.InvestigateAsync(id, default);
        Assert.That(_store.Find(id)!.State, Is.EqualTo(IncidentState.NeedsYou));
    }

    [Test]
    public async Task The_diagnosis_replaces_what_was_only_remembered()
    {
        var first = Desk(new ScriptedModel(Restart));
        await FixOnce(first);
        var id = Open(first).Id;
        await first.InvestigateAsync(id, default);

        var desk = Desk(new ScriptedModel(Restart));
        _store.TryUpdate(id, i => i with { State = IncidentState.NeedsYou, WaitsForLlm = true });
        await desk.InvestigateAsync(id, default);

        Assert.That(_store.Find(id)!.Proposals.Select(p => (p.IsRemembered, p.State)), Is.EqualTo(new[] { (true, ProposalState.Expired), (false, ProposalState.Pending) }));
    }

    [Test]
    public async Task A_dry_run_teaches_nothing()
    {
        _settings.DryRun = true;
        await FixOnce(Desk(new ScriptedModel(Restart)));

        Assert.That(_memory.Lessons.Single().Fixes, Is.Empty);
        Assert.That(_memory.Lessons.Single().Unaided, Is.EqualTo(1));
    }

    [TestCase("attack:203.0.113.7")]
    [TestCase("watch:security:account:eve")]
    public void Attacks_and_changes_of_the_access_are_new_each_time(string key)
    {
        var desk = Desk(new ScriptedModel());
        Open(desk, key);
        Close(desk, key);

        Assert.That(_memory.Lessons, Is.Empty);
    }

    [Test]
    public async Task What_was_seen_the_last_time_is_no_evidence_now()
    {
        var harness = new Recorder();
        var desk = new IncidentDesk(_store, new ProbeCatalog([]), new FirstChecks(new Settings()), harness, new ScriptedModel(Restart), new LlmSettings(), [], _clock, memory: _memory);
        _memory.Learn(new Incident("a", Key, Title, _clock.Now, "b") { Diagnosis = new Diagnosis("", "203.0.113.7 did it", "low") }, _clock.Now);

        await desk.InvestigateAsync(Open(desk).Id, default);

        Assert.That(_store.FindOpen(Key)!.Entries.Select(e => e.Text), Has.Some.Contains("203.0.113.7"));
        Assert.That(harness.Evidence, Is.Not.Null.And.None.Contains("203.0.113.7"));
    }

    private sealed class Recorder : IHarness
    {
        public IReadOnlyList<string>? Evidence { get; private set; }
        public bool DryRun => false;
        public IReadOnlyList<IServerAction> Available => [];
        public ActionMode Mode(string action) => ActionMode.Ask;
        public bool TryTakeAutomaticRun(string action, IReadOnlyDictionary<string, string> arguments) => false;

        public Task<ActionPreview> PlanAsync(string name, IReadOnlyDictionary<string, string> arguments, ActionContext context, CancellationToken cancellation)
        {
            Evidence = context.Evidence;
            return Task.FromResult(new ActionPreview("x"));
        }

        public Task<ActionResult> ExecuteAsync(string name, IReadOnlyDictionary<string, string> arguments, string approvedPreview, ActionContext context, string approvedBy, CancellationToken cancellation) => throw new NotSupportedException();
    }

    [Test]
    public async Task Notes_reach_the_model_where_they_belong_and_survive_a_restart()
    {
        var model = new ScriptedModel(Restart, Restart, Restart);
        var desk = Desk(model);
        var incident = Open(desk);
        _memory.AddNote("The shop is slow on Mondays.", null, "ale", _clock.Now);
        _memory.AddNote("nginx needs the network disk.", incident, "ale", _clock.Now);
        _memory = NewMemory();
        desk = Desk(model);

        await desk.InvestigateAsync(incident.Id, default);
        await desk.InvestigateAsync(Open(desk, "memory").Id, default);
        await desk.InvestigateAsync(desk.Ask("Is all well?").Id, default);

        Assert.That(model.Requests.Select(r => (r.Prompt.Contains("slow on Mondays"), r.Prompt.Contains("network disk"))), Is.EqualTo(new[] { (true, true), (true, false), (true, true) }));
        Assert.That(model.Requests[2].Prompt, Does.Contain($"About \"{Title}\": nginx needs"));
    }

    [Test]
    public void Only_the_notes_that_fit_best_are_there_from_the_start()
    {
        _memory.AddNote("The import of the bakery runs at night.", null, "ale", _clock.Now);
        _memory.AddNote("nginx needs the network disk.", new Incident("a", Key, Title, _clock.Now, "b"), "ale", _clock.Now);
        for (var i = 0; i < 10; i++) _memory.AddNote($"unrelated {i}", null, "ale", _clock.Now);

        var lines = _memory.NotesFor(Key).Split('\n');
        Assert.That(lines, Has.Length.EqualTo(6));
        Assert.That(lines[0], Does.Contain("network disk"), "about this problem");
        Assert.That(lines[^1], Is.EqualTo("(7 more notes are not shown here. The check search_memory finds them.)"));
        Assert.That(_memory.NotesFor(null, "Did the import of the bakery run?").Split('\n')[0], Does.Contain("runs at night"), "has the words of the question");
        Assert.That(new Memory(_memory.Store, new MemorySettings { NotesAtStart = 0 }).NotesFor(Key), Is.EqualTo("(12 more notes are not shown here. The check search_memory finds them.)"));
    }

    [Test]
    public async Task The_model_can_search_but_what_it_finds_is_no_evidence()
    {
        var harness = new Recorder();
        var probe = new SearchMemoryProbe(_memory);
        Assert.That(probe.IsOffered, Is.False, "nothing is there");
        _memory.Learn(new Incident("a", "disk:/", "Disk / is almost full", _clock.Now, "b") { Diagnosis = new Diagnosis("", "203.0.113.7 filled the log", "low") }, _clock.Now);
        _memory.AddNote("The backup fills the disk every Friday.", null, "ale", _clock.Now);
        Assert.That(probe.IsOffered, Is.True);
        var model = new ScriptedModel("""{"step":"check","check":"search_memory","check_arguments":[{"name":"words","value":"disk, log"}]}""", Restart);
        var desk = new IncidentDesk(_store, new ProbeCatalog([probe]), new FirstChecks(new Settings()), harness, model, new LlmSettings(), [], _clock, memory: _memory);

        await desk.InvestigateAsync(Open(desk).Id, default);

        Assert.That(model.Requests[0].Prompt, Does.Not.Contain("203.0.113.7"), "another problem");
        Assert.That(model.Requests[1].Prompt, Does.Contain("203.0.113.7").And.Contain("every Friday"));
        Assert.That(harness.Evidence, Is.Not.Null.And.None.Contains("203.0.113.7"));
        Assert.That(_memory.Find("zebra"), Does.StartWith("Nothing has these words.").And.Contain("- The backup fills").And.Contain("- Disk / is almost full"));
    }

    [Test]
    public async Task Without_the_switch_the_model_gets_nothing_and_Guardkeep_still_learns()
    {
        var path = Path.Combine(_folder.Path, "use.json");
        _memory = new Memory(_memory.Store, new MemorySettings(), path);
        Assert.That(_memory.IsForAi, Is.True);
        _memory.AddNote("The shop is slow on Mondays.", null, "ale", _clock.Now);
        _memory.SwitchForAi(false);
        _memory = new Memory(_memory.Store, new MemorySettings(), path);
        Assert.That(_memory.IsForAi, Is.False, "after a restart");
        Assert.That(new SearchMemoryProbe(_memory).IsOffered, Is.False);

        var model = new ScriptedModel(Restart, Restart);
        var desk = Desk(model);
        await FixOnce(desk);
        Close(desk);
        Assert.That(_memory.Lessons, Has.Count.EqualTo(1));
        await desk.InvestigateAsync(Open(desk).Id, default);

        Assert.That(model.Requests.Select(r => r.Prompt), Has.None.Contains("Mondays").And.None.Contains(Memory.LessonsTitle));
    }

    [Test]
    public void Notes_have_limits_and_everything_can_be_forgotten()
    {
        Assert.Throws<RejectedException>(() => _memory.AddNote("  ", null, "ale", _clock.Now));
        Assert.Throws<RejectedException>(() => _memory.AddNote(new string('x', Memory.MaxNote + 1), null, "ale", _clock.Now));
        for (var i = 0; i < 50; i++) _memory.AddNote($"note {i}", null, "ale", _clock.Now);
        Assert.Throws<RejectedException>(() => _memory.AddNote("one too many", null, "ale", _clock.Now));

        _memory.Learn(new Incident("a", Key, Title, _clock.Now, "b"), _clock.Now);
        Assert.That(_memory.Forget(_memory.Notes[0].Id), Is.EqualTo("note 49"));
        Assert.That(_memory.Forget(Key), Is.EqualTo(Title));
        Assert.That(_memory.Forget(Key), Is.Null);
        Assert.That(NewMemory().Notes, Has.Count.EqualTo(49));
        Assert.That(NewMemory().Lessons, Is.Empty);
    }
}
