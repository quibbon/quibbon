using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using Quibbon.Actions;
using Quibbon.Helper;
using Quibbon.Incidents;
using Quibbon.Owners;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Watches;

namespace Quibbon.Tests;

public class HelperTests
{
    private readonly FakeClock _clock = new();
    private readonly FakeServices _services = new();
    private readonly FakeFirewall _firewall = new();
    private CancellationTokenSource _stop = null!;
    private TempFolder _folder = null!;
    private string _endpoint = "";
    private Task _running = null!;
    private WatchedKeeper? _watched;
    private FakeTerminals? _terminals;

    [SetUp]
    public void SetUp()
    {
        (_folder, _stop, _running, _terminals) = (new TempFolder(), new CancellationTokenSource(), Task.CompletedTask, null);
        _endpoint = OperatingSystem.IsWindows() ? $"quibbon-test-{Guid.NewGuid():N}" : Path.Combine(_folder.Path, "helper.sock");
    }

    [TearDown]
    public async Task TearDown()
    {
        await _stop.CancelAsync();
        await _running;
        _watched?.Dispose();
        _stop.Dispose();
        _folder.Dispose();
    }

    private static Settings Live() => new() { Monitor = { Services = ["nginx"] }, Harness = { DryRun = false, Firewall = { Enabled = true } } };

    private AuditLog Audit => new(Path.Combine(_folder.Path, "audit.jsonl"), _clock);

    private Harness LocalHarness(Settings settings, BlockList blocks) =>
        new([new RestartServiceAction(settings, _services), new BlockAddressAction(settings.Harness.Firewall, blocks, new NeverBlock([]))], settings.Harness, Audit, _clock);

    /// <summary>Starts a helper and returns what the service uses to reach it.</summary>
    private (RemoteHarness Harness, RemoteBlocks Blocks, HelperClient Client) Start(Settings helperSettings, Settings serviceSettings)
    {
        var blocks = new BlockList(_firewall, Path.Combine(_folder.Path, "blocks.json"), Audit, _clock);
        _watched = new WatchedKeeper(helperSettings, new WatchedList(helperSettings, Path.Combine(_folder.Path, "watched.json")), _services, _ => Task.FromResult(new FoundHere(["nginx", "docker:shop"], ["shop.example.com"], "nginx", [])), Audit.Write);
        var server = new HelperServer(helperSettings, new ProbeCatalog([new FakeProbe("system_log", "password=hunter22 all fine")]), LocalHarness(helperSettings, blocks), blocks, _services, new FakeAttacks(), new WatchBoard([], _clock), new FakeChanges(), _watched, e => Assert.Fail(e.ToString()), terminals: _terminals, owners: new OwnerDesk(helperSettings, Audit, _clock, Path.Combine(_folder.Path, "people.json")));
        var listener = HelperTransport.Listen(_endpoint);
        _running = Task.Run(async () =>
        {
            using (listener) await server.RunAsync(listener, _stop.Token);
        });
        var client = new HelperClient(serviceSettings, _endpoint);
        return (new RemoteHarness(LocalHarness(serviceSettings, blocks), client), new RemoteBlocks(client), client);
    }

    [Test]
    public async Task Actions_checks_and_blocks_work_through_the_helper()
    {
        var (harness, blocks, client) = Start(Live(), Live());

        var context = new ActionContext(["8.8.4.4: 900 requests"]);
        var arguments = Args.Of(("address", "8.8.4.4"));
        var plan = await harness.PlanAsync("block_address", arguments, context, default);
        Assert.That((await harness.ExecuteAsync("block_address", arguments, plan.Preview, context, "ale", default)).Succeeded, Is.True);
        Assert.That(_firewall.Blocked, Is.EqualTo(new[] { "8.8.4.4" }));
        Assert.That((await blocks.ListAsync(default)).Single().Address, Is.EqualTo("8.8.4.4"));
        Assert.That(await blocks.UnblockAsync("8.8.4.4", default), Is.True);
        Assert.That(await blocks.UnblockAsync("8.8.4.4", default), Is.False);
        Assert.That(File.ReadAllText(Path.Combine(_folder.Path, "audit.jsonl")), Does.Contain("\"approvedBy\":\"ale\""));

        var output = await new RemoteProbe(new FakeProbe("system_log", "never called"), client).RunAsync(Arguments.Check([], Args.Of()), default);
        Assert.That(output, Does.Contain("all fine").And.Not.Contain("hunter22"));
    }

    [Test]
    public async Task The_helper_knows_the_owners_and_not_the_service()
    {
        using var anna = new TestPasskey("anna");
        using var eve = new TestPasskey("eve");
        var (helper, service) = (Live(), Live());
        helper.Fleet.Access = service.Fleet.Access = "owner";
        helper.Fleet.ApprovalPage = service.Fleet.ApprovalPage = TestPasskey.Page;
        helper.Fleet.Owners = [anna.Line];
        // As if somebody took over the service.
        service.Fleet.Owners = [anna.Line, eve.Line];
        var owners = new RemoteOwners(Start(helper, service).Client);

        async Task<string> Sign(TestPasskey key)
        {
            var asked = new Fleet.ToSign("s", "m", await owners.AskAsync(default), "x", "approve", "Restart nginx.", []);
            return await owners.CheckAsync(new Statement(asked.Server, asked.Machine, asked.Number, asked.Subject, asked.Choice, asked.Text), key.Sign(asked), default);
        }

        Assert.That(await Sign(anna), Is.EqualTo("anna"));
        Assert.That(() => Sign(eve), Throws.InstanceOf<RejectedException>().With.Message.Contains("does not know the passkey"));
        Assert.That(File.ReadAllText(Path.Combine(_folder.Path, "audit.jsonl")), Does.Contain("Restart nginx.").And.Not.Contain("eve"));
    }

    [Test]
    public async Task What_the_dashboard_switched_off_does_not_reach_the_helper()
    {
        var (open, _, client) = Start(Live(), Live());
        var nginx = Args.Of(("service", "nginx"));
        var context = new ActionContext([]);
        var plan = await open.PlanAsync("restart_service", nginx, context, default);
        var settings = Live();
        using var known = new Harness([new RestartServiceAction(settings, _services)], settings.Harness, Audit, _clock, new ActionModes(null));
        var harness = new RemoteHarness(known, client);
        harness.Choose("restart_service", ActionMode.Off, "ale");
        var before = _services.Restarted.Count;

        Assert.That(() => harness.PlanAsync("restart_service", nginx, context, default), Throws.TypeOf<RejectedException>());
        Assert.That((await harness.ExecuteAsync("restart_service", nginx, plan.Preview, context, "ale", default)).Message, Does.StartWith("Not run:"));
        Assert.That(_services.Restarted, Has.Count.EqualTo(before));
        harness.Choose("restart_service", ActionMode.Ask, "ale");
        Assert.That((await harness.ExecuteAsync("restart_service", nginx, plan.Preview, context, "ale", default)).Succeeded, Is.True);
    }

    [Test]
    public async Task The_helper_validates_by_itself_what_the_service_sends()
    {
        var (harness, _, client) = Start(Live(), Live());
        Task Send(HelperOperation operation, string name, params (string, string)[] arguments) => client.SendAsync(new HelperRequest(operation, "", name) { Arguments = Args.Of(arguments) }, default);

        Assert.That(() => Send(HelperOperation.Plan, "run_command", ("command", "id")), Throws.TypeOf<RejectedException>());
        Assert.That(() => Send(HelperOperation.Check, "read_file", ("path", "/etc/shadow")), Throws.TypeOf<RejectedException>());
        Assert.That((await harness.ExecuteAsync("restart_service", Args.Of(("service", "sshd")), "Restart", new ActionContext([]), "x", default)).Succeeded, Is.False);
        Assert.That((await harness.ExecuteAsync("restart_service", Args.Of(("service", "nginx")), "Something harmless", new ActionContext([]), "x", default)).Succeeded, Is.False);
        Assert.That(_services.Restarted, Is.Empty);
    }

    [Test]
    public async Task What_the_dashboard_adds_is_kept_by_the_helper_and_can_be_restarted()
    {
        var service = Live();
        var copy = new WatchedList(service, Path.Combine(_folder.Path, "copy.json"));
        var (harness, _, client) = Start(Live(), service);
        var watched = new RemoteWatched(client, copy);
        var shop = Args.Of(("service", "docker:shop"));

        Assert.That((await harness.ExecuteAsync("restart_service", shop, "", new ActionContext([]), "x", default)).Succeeded, Is.False);
        Assert.That((await watched.LookAsync(default)).Services, Does.Contain("docker:shop"));
        await watched.ChangeAsync(new WatchedChange { Services = ["docker:shop"] }, "ale", default);
        Assert.That(service.Monitor.Services, Is.EqualTo(new[] { "nginx", "docker:shop" }));
        var plan = await harness.PlanAsync("restart_service", shop, new ActionContext([]), default);
        Assert.That((await harness.ExecuteAsync("restart_service", shop, plan.Preview, new ActionContext([]), "ale", default)).Succeeded, Is.True);
        Assert.That(File.ReadAllText(Path.Combine(_folder.Path, "audit.jsonl")), Does.Contain("watched_changed").And.Contain("\"by\":\"ale\""));

        // A service that lost its copy takes it from the helper. One that starts while the helper is away uses its copy.
        var fresh = Live();
        await new RemoteWatched(client, new WatchedList(fresh, null)).SyncAsync(default);
        Assert.That(fresh.Monitor.Services, Does.Contain("docker:shop"));
        var again = Live();
        _ = new WatchedList(again, Path.Combine(_folder.Path, "copy.json"));
        Assert.That(again.Monitor.Services, Does.Contain("docker:shop"));
    }

    [Test]
    public async Task A_terminal_goes_through_the_helper_and_ends_with_the_connection()
    {
        _terminals = new FakeTerminals();
        var (_, _, client) = Start(Live(), Live());
        var buffer = new byte[100];

        await using (var terminal = await new RemoteTerminals(client).OpenAsync(new TerminalInput("", 30, 90), "ale", default))
        {
            Assert.That(_terminals.Asked, Is.EqualTo("30x90 ale"));
            await terminal.SendAsync(new TerminalInput("ls é\r"), default);
            Assert.That(Encoding.UTF8.GetString(buffer, 0, await terminal.ReadAsync(buffer, default)), Is.EqualTo("ls é\r"));
        }

        await _terminals.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using var second = await new RemoteTerminals(client).OpenAsync(new TerminalInput(), "ale", default);
        await second.SendAsync(new TerminalInput("exit"), default);
        Assert.That(await second.ReadAsync(buffer, default), Is.Zero, "The shell ended.");
    }

    [Test]
    public void Without_a_terminal_in_the_settings_the_helper_refuses_one()
    {
        var (_, _, client) = Start(Live(), Live());
        Assert.ThrowsAsync<RejectedException>(() => new RemoteTerminals(client).OpenAsync(new TerminalInput(), "ale", default));
        var off = new Terminals(new TerminalSettings { Account = "shop" }, new ProcessRunner(), Audit, _clock);
        Assert.ThrowsAsync<RejectedException>(() => off.OpenAsync(new TerminalInput(), "ale", default));
    }

    [Test]
    public void Only_without_a_password_the_shell_is_started_by_root()
    {
        var settings = new TerminalSettings { Enabled = true, Account = "shop" };
        Assert.That(Terminals.Arguments(settings, "unit", "/dev/pts/7"), Does.Contain("--uid=nobody").And.Contain("--property=TTYPath=/dev/pts/7"));
        Assert.That(Terminals.Arguments(settings, "unit", "/dev/pts/7").TakeLast(4), Is.EqualTo(new[] { "--", "su", "-l", "shop" }));
        settings.AskPassword = false;
        Assert.That(Terminals.Arguments(settings, "unit", "/dev/pts/7").TakeLast(4), Is.EqualTo(new[] { "--", "runuser", "-l", "shop" }));
    }

    /// <summary>Its shell writes what is typed, until that is "exit".</summary>
    private sealed class FakeTerminals : ITerminals
    {
        public string Asked { get; private set; } = "";
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ITerminal> OpenAsync(TerminalInput size, string by, CancellationToken cancellation)
        {
            Asked = $"{size.Rows}x{size.Columns} {by}";
            return Task.FromResult<ITerminal>(new Echo(Closed));
        }

        private sealed class Echo(TaskCompletionSource closed) : ITerminal
        {
            private readonly Channel<string> _typed = Channel.CreateUnbounded<string>();

            public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation) =>
                await _typed.Reader.ReadAsync(cancellation) is var text && text == "exit" ? 0 : Encoding.UTF8.GetBytes(text, buffer.Span);

            public async Task SendAsync(TerminalInput input, CancellationToken cancellation) => await _typed.Writer.WriteAsync(input.Text, cancellation);

            public ValueTask DisposeAsync()
            {
                closed.TrySetResult();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Test]
    public void Different_settings_are_refused()
    {
        var dry = Live();
        dry.Harness.DryRun = true;
        var (harness, blocks, _) = Start(Live(), dry);

        Assert.That(() => blocks.ListAsync(default), Throws.TypeOf<HelperException>().With.Message.Contains("different settings"));
        Assert.That(() => harness.PlanAsync("restart_service", Args.Of(("service", "nginx")), new ActionContext([]), default), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public async Task Nonsense_does_not_stop_the_helper()
    {
        var (_, blocks, _) = Start(Live(), Live());
        foreach (var bytes in new byte[][] { [], [1], [255, 255, 255, 255], [2, 0, 0, 0, 1, 1] })
        {
            await using var stream = await HelperTransport.ConnectAsync(_endpoint, default);
            if (bytes.Length > 0) await stream.WriteAsync(bytes);
        }

        Assert.That(await blocks.ListAsync(default), Is.Empty);
    }

    // Windows waits five seconds for a pipe that is not there. The code after that is the same.
    [Test, Platform(Exclude = "Win")]
    public async Task Without_a_helper_nothing_runs_and_the_reason_is_told()
    {
        var client = new HelperClient(Live(), _endpoint);
        var harness = new RemoteHarness(LocalHarness(Live(), new BlockList(_firewall, Path.Combine(_folder.Path, "blocks.json"), Audit, _clock)), client);

        var result = await harness.ExecuteAsync("restart_service", Args.Of(("service", "nginx")), "", new ActionContext([]), "x", default);
        Assert.That(result.Message, Does.StartWith("Not run: The Quibbon helper cannot be reached"));
    }

    [Test, Platform("Win"), SupportedOSPlatform("windows")]
    public void The_identity_of_a_service_is_the_one_Windows_uses()
    {
        // A service that every Windows has. Its identity is published by Microsoft.
        Assert.That(PipeListener.ServiceSid("TrustedInstaller").Value, Is.EqualTo("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"));
        Assert.That(new NTAccount(@"NT SERVICE\TrustedInstaller").Translate(typeof(SecurityIdentifier)), Is.EqualTo(PipeListener.ServiceSid("TrustedInstaller")));
    }
}
