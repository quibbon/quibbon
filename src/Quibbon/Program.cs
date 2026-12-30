using Microsoft.AspNetCore.DataProtection;
using Quibbon;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Alerts;
using Quibbon.Attacks;
using Quibbon.Entrances;
using Quibbon.Fleet;
using Quibbon.Helper;
using Quibbon.History;
using Quibbon.Incidents;
using Quibbon.Kits;
using Quibbon.Llm;
using Quibbon.Metrics;
using Quibbon.Owners;
using Quibbon.Phones;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Rules;
using Quibbon.Security;
using Quibbon.Setup;
using Quibbon.Telegram;
using Quibbon.Updates;
using Quibbon.Viewer;
using Quibbon.Watches;

const string EnvironmentPrefix = "QUIBBON_";
const string JoinHub = "--join-hub=", AddDevice = "--add-device=", RemoveDevice = "--remove-device=", AddPhone = "--add-phone=", PhoneFor = "--for=", VerifyRelease = "--verify-release=", MarkedSince = "--marked-since=", Owner = "--owner=", Approver = "--approver=", FirstList = "--list=", LinkOf = "--link=", View = "--view", ViewPort = "--view=";
string[] withValue = [JoinHub, AddDevice, RemoveDevice, AddPhone, PhoneFor, VerifyRelease, MarkedSince, ViewPort, Owner, Approver, FirstList, LinkOf];
string[] options = ["--setup", "--yes", "--check", "--test", "--unblock-all", "--helper", "--use-helper", "--version", "--id", "--kits", "--manage", "--act", "--leave-hub", "--set-ai", "--set-claude", "--set-telegram", "--test-ai", "--client-port", View, "--no-browser", .. withValue];
if (args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal) && !options.Contains(a) && !withValue.Any(o => a.StartsWith(o, StringComparison.Ordinal))) is { } unknown)
{
    Console.Error.WriteLine($"There is no option {unknown}. Options: {string.Join(", ", options)}.");
    return 2;
}

if (args.Contains("--version"))
{
    Console.WriteLine(LocalServer.Version);
    return 0;
}

var checkOnly = args.Contains("--check");
var isHelper = args.Contains("--helper");
var useHelper = args.Contains("--use-helper");
var path = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? DefaultPaths.Settings;

if (args.Contains("--setup")) return await SetupCommand.RunAsync(path, ask: !args.Contains("--yes") && !Console.IsInputRedirected, CancellationToken.None);

string? Value(string option) => args.FirstOrDefault(a => a.StartsWith(option, StringComparison.Ordinal))?[option.Length..];
if (Value(VerifyRelease) is { } package) return ReleaseSignature.Run(package);
if (Value(JoinHub) is { } hubLine) return TrustCommand.Join(path, hubLine, args.Contains("--manage"), Values(Owner), Values(Approver), Value(FirstList), args.Contains("--act"));

IReadOnlyList<string> Values(string option) => [.. args.Where(a => a.StartsWith(option, StringComparison.Ordinal)).Select(a => a[option.Length..])];
if (Value(AddDevice) is { } added) return TrustCommand.AddDevice(path, added);
if (Value(RemoveDevice) is { } removed) return TrustCommand.RemoveDevice(path, removed);
if (args.Contains(View) || Value(ViewPort) is not null)
    return await ViewerApp.RunAsync(args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)), Value(ViewPort), openBrowser: !args.Contains("--no-browser"));
if (args.Contains("--leave-hub")) return TrustCommand.Leave(path);

if (args.Contains("--set-ai") || args.Contains("--set-claude"))
{
    // Each question has its own deadline.
    using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    return await AiCommand.RunAsync(path, Terminal.OfConsole, AiTools.OfThisServer(http, TrustCommand.HasHub(path)), onlyClaude: args.Contains("--set-claude"), CancellationToken.None);
}

if (args.Contains("--set-telegram"))
{
    using var telegram = TelegramApi.CreateClient();
    return await ConnectCommand.SetTelegramAsync(path, Terminal.OfConsole, telegram, TimeSpan.FromMinutes(3), CancellationToken.None);
}

if (args.Contains("--kits")) return await KitCommand.RunAsync(path, CancellationToken.None);

Settings settings;
try
{
    if (!File.Exists(path)) throw new FormatException($"There is no settings file at {Path.GetFullPath(path)}. Create it with --setup, or give the path as the first argument.");
    // Unknown names are errors: a misspelled safety setting must not be ignored in silence.
    settings = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(path)).AddJsonFile(TrustCommand.FileFor(path), optional: true).AddEnvironmentVariables(EnvironmentPrefix).Build()
        .Get<Settings>(o => o.ErrorOnUnknownConfiguration = true) ?? new Settings();
}
catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidDataException)
{
    Console.Error.WriteLine($"The settings cannot be read: {SettingsCheck.Explain(e)}");
    return 2;
}

IReadOnlyList<string> problems = [.. KitFiles.Load(settings, KitFiles.FolderFor(path)), .. SettingsCheck.Problems(settings)];
if (problems.Count > 0)
{
    foreach (var problem in problems) Console.Error.WriteLine(problem);
    return 2;
}

if (Value(AddPhone) is { } phone)
{
    using var known = new AccountBook(AccountBook.FileIn(Path.GetFullPath(settings.DataPath.Length > 0 ? settings.DataPath : DefaultPaths.Data)), TimeProvider.System);
    return TrustCommand.AddPhone(path, settings, phone, TimeProvider.System, Console.Out, Value(PhoneFor), known);
}

if (args.Contains("--client-port"))
{
    // For install.sh and "quibbon restart".
    if (EntrancePort.ForSystemd(settings) is { } low) Console.WriteLine(low);
    return 0;
}

if (checkOnly)
{
    if (await EntrancePort.TakenAsync(settings, new ProcessRunner(), CancellationToken.None) is { } taken)
    {
        Console.Error.WriteLine(taken);
        return 2;
    }

    Console.WriteLine("The settings are valid.");
    return 0;
}

if (Value(MarkedSince) is { } seconds)
{
    // For the way back to Guardkeep, which does not find what has the marks of Quibbon.
    var changes = Path.Combine(Path.GetFullPath(settings.HelperDataPath.Length > 0 ? settings.HelperDataPath : DefaultPaths.HelperData), "changes.json");
    var since = DateTimeOffset.FromUnixTimeSeconds(long.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture));
    foreach (var change in ServerChanges.MarkedSince(changes, since)) Console.WriteLine($"- {change.Title}");
    return 0;
}

if (args.Contains("--unblock-all"))
{
    // For the uninstallation: without Quibbon, nothing would end the blocks.
    var remote = new RemoteBlocks(new HelperClient(settings, HelperProtocol.DefaultEndpoint));
    try
    {
        foreach (var block in await remote.ListAsync(CancellationToken.None))
        {
            await remote.UnblockAsync(block.Address, CancellationToken.None);
            Console.WriteLine($"{block.Address} is no longer blocked.");
        }

        return 0;
    }
    catch (Exception e) when (e is IOException or RejectedException)
    {
        Console.Error.WriteLine($"Not every block could be removed: {e.Message}");
        return 1;
    }
}

if (isHelper)
{
    IHelperListener listener;
    try
    {
        listener = HelperTransport.Listen(HelperProtocol.DefaultEndpoint);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine($"The helper cannot listen on {HelperProtocol.DefaultEndpoint}. Is another one running? {e.Message}");
        return 1;
    }

    using var _ = listener;
    var helperData = Path.GetFullPath(settings.HelperDataPath.Length > 0 ? settings.HelperDataPath : DefaultPaths.HelperData);
    DefaultPaths.CreatePrivate(helperData);
    var helper = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "quibbon", ContentRootPath = AppContext.BaseDirectory });
    helper.Logging.AddSimpleConsole().AddFilter("Microsoft", LogLevel.Warning).AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
    helper.Services.AddSystemd().AddWindowsService(o => o.ServiceName = "quibbon-helper");
    ServerParts.Add(helper.Services, settings, helperData);
    if (!settings.Harness.DryRun) helper.Services.AddHostedService<BlockService>();
    helper.Services.AddSingleton(listener).AddHostedService<HelperService>().AddHostedService<RestoreService>();
    if (settings.Monitor.Changes.Enabled) helper.Services.AddHostedService<TimelineService>();
    await helper.Build().RunAsync();
    return 0;
}

var data = Path.GetFullPath(settings.DataPath.Length > 0 ? settings.DataPath : DefaultPaths.Data);
DefaultPaths.CreatePrivate(data);
var identity = Identity.LoadOrCreate(Path.Combine(data, "identity.pem"));
if (args.Contains("--id"))
{
    if (Value(LinkOf) is { } link)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        return await LinkCommand.RunAsync(link, identity.Id, [.. OwnerKey.AllOf(settings.Fleet).Where(o => !o.OnlyApproves).Select(o => o.Id)], http, Console.Out, Console.Error, CancellationToken.None);
    }

    TrustCommand.ShowId(settings, identity.Id);
    return 0;
}

var token = DashboardAuth.LoadOrCreateToken(Path.Combine(data, "dashboard-token"));

using var accounts = new AccountBook(AccountBook.FileIn(data), TimeProvider.System) { HasNamesPerClient = settings.ClientAccess.Enabled };

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
// Only the settings file and QUIBBON_ variables count; an appsettings.json or ASPNETCORE_URLS lying around must not change anything.
builder.Configuration.Sources.Clear();
builder.Configuration.AddInMemoryCollection();
builder.WebHost.UseUrls(settings.Dashboard.Url);
builder.Host.UseSystemd().UseWindowsService(o => o.ServiceName = "quibbon");
builder.Logging.AddFilter("Microsoft", LogLevel.Warning).AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information).AddFilter("System.Net.Http", LogLevel.Warning);

var services = builder.Services;
ServerParts.Add(services, settings, data);
services.AddSingleton(settings.Telegram);
services.AddDataProtection().SetApplicationName("quibbon").PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(data, "keys")));
DashboardAuth.AddTo(services, identity.Id, token, accounts, new SignIns(Path.Combine(data, "sign-ins.json"), TimeProvider.System));

services.AddSingleton<IMetricsReader, MetricsReader>();
services.AddSingleton(new WebsiteChecker(WebsiteChecker.CreateClient()));
services.AddSingleton<AttackWatch>().AddSingleton<SitePlaces>().AddSingleton<Collector>();
services.AddSingleton<IWatchSource>(p => new WatchSources(ServerParts.OpenWatches(p, settings), useHelper ? new RemoteWatches(p.GetRequiredService<HelperClient>()) : p.GetRequiredService<WatchBoard>()));
var autoBlock = new AutoBlock(Path.Combine(data, "auto-block.json"), TimeProvider.System);
services.AddSingleton(new ActionModes(Path.Combine(data, "action-modes.json")));
services.AddSingleton(autoBlock).AddSingleton(new RuleEngine(settings.Monitor, settings.Attacks.MaxPerHour, autoBlock));
services.AddSingleton(new RulesFirst(Path.Combine(data, "rules-first.json")));
var store = new IncidentStore(Path.Combine(data, "incidents.json"));
services.AddSingleton(store);
// As with the tokens, what a hub finds from outside counts for the hub.
var countedStores = new List<IncidentStore> { store };
var problemBook = new ProblemBook(Path.Combine(data, "identified.json"), TimeProvider.System, () => countedStores.SelectMany(s => s.All));
store.Changed = problemBook.Follow;
services.AddSingleton(problemBook);

// What visitors would see counts: the hub visits the websites of its servers from outside. Where it cannot, the server itself says it.
StatusPages NewStatusPages(IServiceProvider p)
{
    var (hub, latest) = (p.GetService<Hub>(), p.GetRequiredService<LatestSnapshot>());
    return new StatusPages(Path.Combine(data, "status.json"),
        (server, site) => server == Hub.Local ? latest.Current?.Websites.FirstOrDefault(w => w.Name == site)?.Up : hub?.Find(server) is { } member ? member.Outside.FirstOrDefault(o => o.Name == site)?.IsUp ?? Inside(member).FirstOrDefault(s => s.Name == site).IsUp : null,
        () => (latest.Current?.Websites.Select(w => (Hub.Local, w.Name)) ?? []).Concat(hub?.OfTeam.Where(m => m.Name != Hub.Local).SelectMany(m => m.Outside.Select(o => o.Name).Concat(Inside(m).Select(s => s.Name)).Select(s => (m.Name, s))) ?? []),
        TimeProvider.System, p.GetRequiredService<ILogger<StatusPages>>());

    static IEnumerable<(string Name, bool? IsUp)> Inside(Member member) =>
        (member.Summary?.Websites ?? []).Where(s => s is { Name: not null }).Select(s => (Text.OneLine(s.Name, 100), member.IsOnline ? s.IsUp : null));
}

ILanguageModel NewModel(IServiceProvider p)
{
    // Each request has its own deadline, because a local model can need minutes.
    var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    var runner = p.GetRequiredService<IProcessRunner>();
    return settings.LlmProvider switch
    {
        "openai" => new OpenAiCompatibleModel(http, settings.Llm),
        "claude" => new ClaudeModel(http, settings.Llm),
        "claude-cli" => new ClaudeCliModel(runner, settings.Llm),
        "codex-cli" => new CodexCliModel(runner, settings.Llm),
        "hub" => p.GetRequiredService<HubModel>(),
        _ => new NoModel(),
    };
}

if (settings.LlmProvider == "hub") services.AddSingleton(p => new HubModel(settings.Fleet.Access is "manage" or "owner", TimeProvider.System));
var ownModel = settings.LlmProvider is not ("hub" or "none");
var turn = new SemaphoreSlim(1, 1);
services.AddSingleton(p => settings.Hub.Enabled && ownModel ? new TakingTurns(NewModel(p), turn) : NewModel(p));

services.AddSingleton<OverviewProbe>().AddSingleton<FirstChecks>();
if (useHelper)
{
    services.AddSingleton(new HelperClient(settings, HelperProtocol.DefaultEndpoint));
    services.AddSingleton<IHarness, RemoteHarness>().AddSingleton<IBlocks, RemoteBlocks>().AddSingleton<IAttackReader, RemoteAttacks>().AddSingleton<IChanges, RemoteChanges>().AddSingleton<IWatched, RemoteWatched>().AddSingleton<ITimeline, RemoteTimeline>().AddSingleton<ITerminals, RemoteTerminals>().AddSingleton<IOwners, RemoteOwners>();
    // The last registration counts.
    services.AddSingleton<IServiceManager>(p => new ServicesAndContainers(ServerParts.SystemServices(p.GetRequiredService<IProcessRunner>()), new RemoteContainers(p.GetRequiredService<HelperClient>())));
}
else
{
    services.AddSingleton<IHarness>(p => p.GetRequiredService<Harness>()).AddSingleton<IBlocks>(p => p.GetRequiredService<BlockList>()).AddSingleton<IAttackReader>(p => p.GetRequiredService<AttackReader>()).AddSingleton<IChanges>(p => p.GetRequiredService<ServerChanges>()).AddSingleton<IWatched>(p => p.GetRequiredService<WatchedKeeper>());
    if (!settings.Harness.DryRun) services.AddHostedService<BlockService>();
    services.AddHostedService<RestoreService>().AddSingleton<ITimeline>(p => p.GetRequiredService<Timeline>()).AddSingleton<ITerminals>(p => p.GetRequiredService<Terminals>()).AddSingleton<IOwners>(p => p.GetRequiredService<OwnerDesk>());
    if (settings.Monitor.Changes.Enabled) services.AddHostedService<TimelineService>();
}

services.AddSingleton(p => ServerParts.Catalog(p, settings, probe => useHelper ? new RemoteProbe(probe, p.GetRequiredService<HelperClient>()) : probe, p.GetRequiredService<OverviewProbe>(), new SearchMemoryProbe(p.GetService<Memory>()), new HistoryProbe(p.GetService<Trends>())));

services.AddSingleton(p => ActivatorUtilities.CreateInstance<IncidentDesk>(p, settings.Llm));
if (settings.Memory.Store != MemoryStores.None) services.AddSingleton(new Memory(MemoryStores.Known[settings.Memory.Store](settings.Memory, data), settings.Memory, Path.Combine(data, "memory-use.json")));
if (settings.Monitor.History.Enabled) services.AddSingleton(new Trends(Path.Combine(data, "trends.json"), settings.Monitor.History.Days));
services.AddSingleton<LatestSnapshot>().AddSingleton<LocalServer>();
services.AddSingleton<LogNotifier>().AddSingleton<INotifier>(p => p.GetRequiredService<LogNotifier>()).AddSingleton<IAnnouncer>(p => p.GetRequiredService<LogNotifier>());
services.AddHostedService<MonitorService>();
services.AddHostedService<InvestigationService>();
services.AddSingleton(p => new AutomationSchedule(settings.Automations, name => p.GetRequiredService<IncidentStore>().All.FirstOrDefault(i => i.Automation == name)?.OpenedAt, TimeProvider.System, Path.Combine(data, "automations.json")));
// The questions across servers count for the hub.
services.AddSingleton(p => new TokenBook(Path.Combine(data, "tokens.json"), TimeProvider.System, () => [.. p.GetRequiredService<IncidentStore>().All, .. p.GetKeyedService<IncidentStore>("fleet")?.All ?? []]));
services.AddSingleton(new AlertSwitches(Path.Combine(data, "alerts.json")));
services.AddHostedService<AutomationService>();
services.AddSingleton(new Told(Path.Combine(data, "told.json"))).AddSingleton(new DotNetReleases(DotNetReleases.CreateClient()));
if (settings.Updates.Check)
    services.AddHostedService(p => new UpdateWatch(c => p.GetRequiredService<DotNetReleases>().ProblemOfAsync(Environment.Version, c), p.GetRequiredService<LatestSnapshot>(), p.GetRequiredService<Told>(), p.GetServices<IAnnouncer>(), p.GetRequiredService<ILogger<UpdateWatch>>()));
services.AddSingleton(p => new Weekly(p.GetRequiredService<LocalServer>(), p.GetService<Hub>(), !settings.Fleet.Enabled, Path.Combine(data, "weekly.json"), p.GetServices<IAnnouncer>(), TimeProvider.System, p.GetRequiredService<ILogger<Weekly>>())).AddHostedService(p => p.GetRequiredService<Weekly>());
// On a server that leaves its messages to the hub, the hub also sends the summary.
if (!settings.Fleet.Enabled || settings.AlertsItself)
    services.AddHostedService(p => new AttackDigest(p.GetRequiredService<LocalServer>(), p.GetService<Hub>(), p.GetRequiredService<Told>(), p.GetServices<IAnnouncer>(), TimeProvider.System, p.GetRequiredService<ILogger<AttackDigest>>()));
services.AddSingleton(p => NewStatusPages(p)).AddHostedService(p => p.GetRequiredService<StatusPages>());
services.AddHostedService<RestartWatch>();
services.AddSingleton(new JobBook(Path.Combine(data, "jobs.json"), TimeProvider.System));
services.AddSingleton(new NewHere(Path.Combine(data, "new.json"), TimeProvider.System));
if (settings.Monitor is { TellNew: true, ChangeOnDashboard: true }) services.AddHostedService<NewHereWatch>();
services.AddSingleton(identity);
if (settings.Fleet.Enabled) services.AddSingleton(settings.Fleet).AddSingleton<FleetLink>().AddSingleton<ICallee>(p => p.GetRequiredService<FleetLink>()).AddHostedService(p => p.GetRequiredService<FleetLink>());
if (settings.Fleet is { Enabled: true, HubAwayMinutes: > 0 })
    services.AddHostedService(p => new HubWatch(settings.Fleet, () => p.GetRequiredService<FleetLink>().LastHeard, OutsideNetwork.IsOnlineAsync, p.GetRequiredService<Told>(), p.GetServices<IAnnouncer>(), TimeProvider.System, p.GetRequiredService<ILogger<HubWatch>>()));
if (settings.Hub.Enabled)
{
    var fleetStore = new IncidentStore(Path.Combine(data, "fleet.json"));
    services.AddKeyedSingleton("fleet", fleetStore);
    countedStores.Add(fleetStore);
    fleetStore.Changed = problemBook.Follow;
    services.AddSingleton(settings.Hub).AddSingleton<HubLinks>().AddSingleton<ICallee>(p => p.GetRequiredService<HubLinks>()).AddHostedService(p => p.GetRequiredService<HubLinks>()).AddHostedService<HubService>();
    services.AddSingleton(new ClientBook(ClientBook.FileIn(data), TimeProvider.System)).AddSingleton(new ClientUse(ClientUse.FileIn(data), TimeProvider.System));
    var modelForKeys = settings.Hub.ClientKeyModel is { Length: > 0 } chosen ? chosen : settings.LlmProvider == "claude" ? settings.Llm.Model : LlmSettings.UsualClaude;
    services.AddSingleton(p => new ClientLog(ClientLog.FolderIn(data), p.GetRequiredService<Hub>(), TimeProvider.System, p.GetRequiredService<ILogger<ClientLog>>()));
    services.AddSingleton(_ => new AiKeys(AiKeys.FileIn(data), modelForKeys, settings.Llm.TimeoutSeconds, AiKeys.CreateClient(), TimeProvider.System));
    services.AddSingleton(p => new ClientAi(p.GetRequiredService<Hub>(), p.GetRequiredService<ClientBook>(), p.GetRequiredService<ClientUse>(), p.GetRequiredService<AiKeys>(), settings.Hub.AiCounting, ownModel ? () => NewModel(p) : null, turn, p.GetRequiredService<ILogger<ClientAi>>()));
    services.AddHostedService(p => new ClientCare(p.GetRequiredService<ClientBook>(), p.GetRequiredService<ClientUse>(), p.GetRequiredService<AiKeys>(), p.GetRequiredService<Told>(), p.GetServices<IAnnouncer>(), p.GetService<ClientAlerts>(), TimeProvider.System, p.GetRequiredService<ILogger<ClientCare>>()));
    services.AddSingleton(p => new Hub(Path.Combine(data, "servers.json"), p.GetRequiredService<LocalServer>(), TimeProvider.System) { Calling = (server, request) => p.GetRequiredService<ClientLog>().Calling(server, request), LetsTeamLook = settings.Hub.ForCustomers ? p.GetRequiredService<ClientBook>().LetsTeamLook : null });
    services.AddKeyedSingleton("fleet", (p, _) => FleetLead.CreateDesk(p.GetRequiredService<Hub>(), fleetStore, p.GetRequiredService<ILanguageModel>(), settings.Llm, p.GetServices<INotifier>(), TimeProvider.System, p.GetRequiredService<TokenBook>(),
        incident => p.GetRequiredService<ClientAi>().ForProblem(OutsideWatch.ServerOf(incident.RuleKey)), p.GetRequiredService<RulesFirst>()));
    services.AddSingleton(p => new FleetLead(p.GetRequiredService<Hub>(), fleetStore, p.GetRequiredKeyedService<IncidentDesk>("fleet"), LocalServer.DescribeLlm(settings)));
    services.AddHostedService(p => new SharedLlm(p.GetRequiredService<Hub>(), settings.Hub, LocalServer.DescribeLlm(settings), p.GetRequiredService<ClientAi>(), TimeProvider.System, p.GetRequiredService<ILogger<SharedLlm>>()));
    services.AddSingleton(p => new Rollout(p.GetRequiredService<Hub>(), Path.Combine(data, "rollout.json"), p.GetServices<IAnnouncer>(), TimeProvider.System, p.GetRequiredService<ILogger<Rollout>>())).AddHostedService(p => p.GetRequiredService<Rollout>());
    if (settings.Hub.CheckWebsites)
        services.AddHostedService(p => new OutsideWatch(p.GetRequiredService<Hub>(), fleetStore, p.GetRequiredKeyedService<IncidentDesk>("fleet"), OutsideNetwork.CreateClient(), OutsideNetwork.IsOnlineAsync, TimeProvider.System, p.GetRequiredService<ILogger<OutsideWatch>>()));
    // AddHostedService would skip a second one of the same type.
    services.AddSingleton<IHostedService>(p => new InvestigationService(p.GetRequiredKeyedService<IncidentDesk>("fleet")));
    services.AddSingleton(p => new Desks([(p.GetRequiredService<IncidentStore>(), p.GetRequiredService<IncidentDesk>()), (fleetStore, p.GetRequiredKeyedService<IncidentDesk>("fleet"))], p.GetRequiredService<FleetLead>().Ask));
}
else
{
    services.AddSingleton(p => new Desks([(p.GetRequiredService<IncidentStore>(), p.GetRequiredService<IncidentDesk>())], question => p.GetRequiredService<IncidentDesk>().Ask(question)));
}

if (settings.Devices.Count > 0) services.AddSingleton<ICallee, DeviceGate>();
// The last of these, so it stops first and nobody gets a new connection to something that has stopped.
if (settings.Devices.Count > 0 || settings.Hub is { Enabled: true, AcceptCalls: true } || Peer.Parse(settings.Fleet.Hub) is { HasAddress: false }) services.AddHostedService<LinkService>();

if (settings.Telegram.Enabled)
{
    services.AddSingleton<ITelegramApi>(new TelegramApi(TelegramApi.CreateClient(), settings.Telegram.Token));
    services.AddSingleton<TelegramNotifier>().AddSingleton<INotifier>(p => p.GetRequiredService<TelegramNotifier>()).AddSingleton<IAnnouncer>(p => p.GetRequiredService<TelegramNotifier>());
    services.AddHostedService<TelegramService>();
}

if (settings.Email.Enabled) AddChannel(p => new EmailAlerts(settings.Email, p.GetRequiredService<ILogger<EmailAlerts>>()));
foreach (var hook in settings.Webhooks) AddChannel(p => new WebhookAlerts(hook, WebhookAlerts.CreateClient(), p.GetRequiredService<ILogger<WebhookAlerts>>()));

if (settings.Phone.Enabled)
{
    // The sender must be reachable for the message service, and this is the only address that is public anyway.
    services.AddSingleton(new PhoneBook(Path.Combine(data, "phones.json"), settings.Phones, TimeProvider.System, accounts));
    services.AddSingleton(new WebPush(WebPush.LoadOrCreateKey(Path.Combine(data, "push-key.pem")), new HttpClient(OutsideNetwork.CreateHandler(redirects: 0)) { Timeout = TimeSpan.FromSeconds(20) }, new Uri(settings.Phone.Url).GetLeftPart(UriPartial.Authority), TimeProvider.System));
    AddChannel(p => new PhoneAlerts(p.GetRequiredService<PhoneBook>(), p.GetRequiredService<WebPush>(), Environment.MachineName.ToLowerInvariant(), p.GetRequiredService<ILogger<PhoneAlerts>>()));
    services.AddSingleton(p => new PhoneApp(settings, p.GetRequiredService<PhoneBook>(), p.GetRequiredService<WebPush>(), data, p, TimeProvider.System, p.GetRequiredService<ILogger<PhoneApp>>())).AddHostedService(p => p.GetRequiredService<PhoneApp>());
}

if (settings.ClientAccess.Enabled)
{
    services.AddSingleton(new PeopleBook(PeopleBook.FileIn(data), accounts, new Uri(settings.ClientAccess.ApprovalPage), TimeProvider.System)).AddSingleton(new ServerCodes(TimeProvider.System));
    services.AddSingleton<PeopleCare>().AddHostedService(p => p.GetRequiredService<PeopleCare>()).AddSingleton(TimeProvider.System);
    // With a key of its own, so that nothing of the phones works for clients, or the other way round.
    services.AddSingleton(p => new ClientAlerts(settings, p.GetRequiredService<Hub>(), p.GetRequiredService<ClientBook>(), accounts,
        new WebPush(WebPush.LoadOrCreateKey(Path.Combine(data, "client-push-key.pem")), new HttpClient(OutsideNetwork.CreateHandler(redirects: 0)) { Timeout = TimeSpan.FromSeconds(20) }, new Uri(settings.ClientAccess.Url).GetLeftPart(UriPartial.Authority), TimeProvider.System),
        Path.Combine(data, "client-alerts.json"), TimeProvider.System, p.GetRequiredService<ILogger<ClientAlerts>>())).AddHostedService(p => p.GetRequiredService<ClientAlerts>());
    services.AddSingleton(p => new ClientApp(settings, accounts, p.GetRequiredService<ClientBook>(), data, p.GetRequiredService<ClientAlerts>(), p.GetRequiredService<AiKeys>(), p, TimeProvider.System, p.GetRequiredService<ILogger<ClientApp>>())).AddHostedService(p => p.GetRequiredService<ClientApp>());
}

void AddChannel(Func<IServiceProvider, AlertChannel> create)
{
    // There can be several of the same type, so each is made once and registered under all its roles.
    AlertChannel? channel = null;
    var once = new Lock();
    AlertChannel Get(IServiceProvider p)
    {
        lock (once) return channel ??= create(p);
    }

    services.AddSingleton(Get).AddSingleton<INotifier>(Get).AddSingleton<IAnnouncer>(Get).AddSingleton<IHostedService>(Get);
}

var app = builder.Build();
if (args.Contains("--test-ai")) return await new SelfTest(app.Services, settings, Console.Out).RunAiAsync(CancellationToken.None) == 0 ? 0 : 1;
if (args.Contains("--test")) return await new SelfTest(app.Services, settings, Console.Out).RunAsync(useHelper, CancellationToken.None) == 0 ? 0 : 1;
Dashboard.Map(app, token);
app.Lifetime.ApplicationStarted.Register(() =>
    app.Logger.LogInformation("Dashboard: {Url} (token in {File}). Actions: {Mode}.", settings.Dashboard.Url, Path.Combine(data, "dashboard-token"), settings.Harness.DryRun ? "dry run, nothing is changed" : "live"));
if (accounts.IsLost) app.Logger.LogError("The accounts could not be read, so nobody has one now. The file is still there as {File}.unreadable. Sign in with the token.", AccountBook.FileIn(data));
if (settings.Telegram is { Enabled: true, Account.Length: > 0 } && accounts.FindByName(settings.Telegram.Account) is not { Client.Length: 0 })
    app.Logger.LogWarning("The Telegram chat belongs to the account {Name}, which does not exist or belongs to a client, so it can only receive messages. These are about all servers", settings.Telegram.Account);
if (!useHelper && Environment.IsPrivilegedProcess)
    app.Logger.LogWarning("Quibbon runs with full rights and without its helper. For a server, use the install script, which separates the two.");
await app.RunAsync();
return 0;

internal static class DefaultPaths
{
    public static string Settings => OperatingSystem.IsWindows() ? Path.Combine(ProgramData, "quibbon.json") : "/etc/quibbon/quibbon.json";
    public static string Data => OperatingSystem.IsWindows() ? Path.Combine(ProgramData, "data") : "/var/lib/quibbon";

    public static string HelperData => OperatingSystem.IsWindows() ? Path.Combine(ProgramData, "helper") : "/var/lib/quibbon-helper";

    private static string ProgramData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "quibbon");

    /// <summary>The data holds the dashboard token and backups of configuration files, so on Linux only the owner may look in.
    /// On Windows the install script sets the access list.</summary>
    public static void CreatePrivate(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
