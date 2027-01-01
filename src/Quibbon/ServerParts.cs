using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Entrances;
using Quibbon.Helper;
using Quibbon.History;
using Quibbon.Incidents;
using Quibbon.Kits;
using Quibbon.Owners;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Security;
using Quibbon.Setup;
using Quibbon.Watches;

namespace Quibbon;

/// <summary>What touches the server: the checks that need rights, and the actions. It runs in the helper, or in a Quibbon without one.</summary>
internal static class ServerParts
{
    /// <summary>The specific checks come first: small models tend to take what is at the top of the list.</summary>
    public static ProbeCatalog Catalog(IServiceProvider services, Settings settings, Func<IProbe, IProbe> wrap, params IProbe[] more)
    {
        List<IProbe> others = [.. Probes(services, settings).Select(wrap), .. more];
        var runner = services.GetRequiredService<KitRunner>();
        // Applications can be added on the dashboard.
        return new ProbeCatalog(() => [.. KitParts.Probes(settings, runner).Select(wrap), .. others]);
    }

    private static IEnumerable<IProbe> Probes(IServiceProvider services, Settings settings)
    {
        yield return Create<ServiceProbe>(services);
        yield return Create<LogProbe>(services);
        yield return Create<TopClientsProbe>(services);
        if (settings.Diagnostics.Directories.Count > 0) yield return Create<DirectorySizeProbe>(services);
        if (settings.Harness.AppSettings.Count > 0) yield return Create<AppSettingProbe>(services);
        yield return Create<ContainerUsageProbe>(services);
        if (WatchesUnits(settings)) yield return Create<FailedUnitProbe>(services);
        if (WatchesWindowsFailures(settings)) yield return Create<WindowsFailedProbe>(services);
        if (WatchesSecurity(settings)) yield return OperatingSystem.IsWindows() ? Create<WindowsAccessProbe>(services) : Create<AccessProbe>(services);
        if (TestsHardening(settings)) yield return Create<HardeningProbe>(services);
        if (SqlInstances(settings) is { Count: > 0 } instances) yield return new SqlServerProbe(services.GetRequiredService<SqlServer>(), instances);
        if (Iis.IsHere) yield return Create<IisProbe>(services);
        if (settings.Monitor.Changes.Enabled) yield return new RecentChangesProbe(services.GetRequiredService<Timeline>(), TimeProvider.System);
        yield return Create<PortsProbe>(services);
        yield return Create<ProcessesProbe>(services);
        yield return Create<SystemLogProbe>(services);
        yield return Create<FailedLoginsProbe>(services);
    }

    /// <summary>What needs rights to be seen. To add your own, write a kit, or implement another <see cref="IWatch"/> and add it here.</summary>
    private static IEnumerable<IWatch> Watches(IServiceProvider services, Settings settings, string data)
    {
        var system = settings.Monitor.System;
        if (OperatingSystem.IsLinux() && system.Enabled)
        {
            if (AptPackages.IsUsed && system.SecurityUpdateDays >= 0) yield return ActivatorUtilities.CreateInstance<UpdatesWatch>(services, system, Path.Combine(data, "updates.json"));
            yield return ActivatorUtilities.CreateInstance<RebootWatch>(services, system, RebootWatch.Flag);
            if (WatchesUnits(settings)) yield return Create<FailedUnitsWatch>(services);
            yield return ActivatorUtilities.CreateInstance<ResourcesWatch>(services, system);
            if (system.DiskHealth && DiskHealthWatch.Program is not null) yield return Create<DiskHealthWatch>(services);
        }

        if (OperatingSystem.IsWindows() && system.Enabled)
        {
            if (system.SecurityUpdateDays >= 0) yield return ActivatorUtilities.CreateInstance<WindowsUpdatesWatch>(services, system, Path.Combine(data, "updates.json"));
            yield return new WindowsRebootWatch(system, Path.Combine(data, "reboot.json"), TimeProvider.System);
            if (WatchesWindowsFailures(settings)) yield return Create<WindowsFailuresWatch>(services);
            yield return ActivatorUtilities.CreateInstance<WindowsResourcesWatch>(services, system);
            if (system.DiskHealth) yield return Create<WindowsDiskHealthWatch>(services);
        }

        if (WatchesSecurity(settings)) yield return services.GetRequiredService<SecurityWatch>();
        if (TestsHardening(settings)) yield return services.GetRequiredService<Hardening>();
        if (settings.Monitor.WebErrors.Enabled)
            foreach (var log in settings.Diagnostics.Logs.Where(l => !settings.Diagnostics.IsAddedLog(l.Name))) yield return ActivatorUtilities.CreateInstance<WebErrorsWatch>(services, log, settings.Monitor.WebErrors);
        if (Iis.IsHere)
        {
            yield return new IisWatch(services.GetRequiredService<IProcessRunner>());
            if (settings.Monitor.WebErrors.Enabled)
                foreach (var log in WebLogFinder.OfIis().Where(l => !settings.Diagnostics.Logs.Exists(n => !settings.Diagnostics.IsAddedLog(n.Name) && n.Path.Equals(l, StringComparison.OrdinalIgnoreCase))))
                    yield return ActivatorUtilities.CreateInstance<WebErrorsWatch>(services, new NamedPath { Name = log[Iis.LogPrefix.Length..], Path = log }, settings.Monitor.WebErrors);
        }

        foreach (var instance in SqlInstances(settings)) yield return new SqlServerWatch(instance, settings.Monitor.SqlServer, services.GetRequiredService<SqlServer>());
        foreach (var watch in KitParts.Watches(settings, services.GetRequiredService<KitRunner>())) yield return watch;
    }

    /// <summary>The same, for what the dashboard can add and remove.</summary>
    private static IEnumerable<IWatch> MovingWatches(IServiceProvider services, Settings settings, string data)
    {
        foreach (var backup in settings.Monitor.Backups) yield return ActivatorUtilities.CreateInstance<BackupWatch>(services, backup);
        foreach (var backup in settings.Monitor.Backups.Where(b => b.Test is not null)) yield return ActivatorUtilities.CreateInstance<RestoreWatch>(services, backup);
        foreach (var watch in KitParts.Watches(settings.AddedKitPlaces(), services.GetRequiredService<KitRunner>())) yield return watch;
        if (settings.Monitor.Services.Exists(ServiceNames.IsContainer)) yield return Create<ContainerWatch>(services);
        if (settings.Monitor.Containers.ImageDays > 0 && settings.Monitor.Services.Exists(ServiceNames.IsContainer)) yield return ActivatorUtilities.CreateInstance<ImageWatch>(services, Path.Combine(data, "images.json"));
        if (settings.Monitor.WebConfiguration)
            foreach (var service in ReloadServiceAction.Choices(settings)) yield return ActivatorUtilities.CreateInstance<WebConfigurationWatch>(services, service);
    }

    /// <summary>Where changes on the server are seen. To add your own, implement <see cref="IEventSource"/> and add it here.</summary>
    private static IEnumerable<IEventSource> EventSources(IServiceProvider services, Settings settings)
    {
        var (docker, changes) = (services.GetRequiredService<DockerClient>(), settings.Monitor.Changes);
        yield return new BootSource();
        if (OperatingSystem.IsWindows()) yield return Create<WindowsUpdateSource>(services);
        if (AptPackages.IsUsed) yield return new PackageSource(PackageSource.Log, TimeProvider.System);
        if (OperatingSystem.IsLinux() && FailedUnitsWatch.HasSystemd) yield return new ServiceSource(services.GetRequiredService<IProcessRunner>(), settings, TimeProvider.System);
        yield return new ContainerSource(docker, TimeProvider.System, () => DockerClient.IsHere);
        yield return new FileSource([.. FileSource.UsualPlaces(), .. settings.Harness.AppSettings.Select(s => s.File), .. changes.Files], changes.Ignore, TimeProvider.System,
            async c => DockerClient.IsHere ? await FileSource.OfComposeAsync(docker, c) : []);
    }

    /// <summary>What needs none.</summary>
    public static WatchBoard OpenWatches(IServiceProvider services, Settings settings)
    {
        var certificates = settings.Monitor.Certificates;
        IEnumerable<IWatch> OfWebsites() => !certificates.Enabled ? [] : settings.Monitor.CertificateSites().Select(site => ActivatorUtilities.CreateInstance<CertificateWatch>(services, site, certificates));
        IEnumerable<IWatch> ofPhones = certificates.Enabled && settings.Phone.Enabled ? [new PhoneCertificateWatch(settings.Phone, certificates, TimeProvider.System)] : [];
        IEnumerable<IWatch> ofClients = certificates.Enabled && settings.ClientAccess.Enabled ? [new ClientCertificateWatch(settings.ClientAccess, certificates, TimeProvider.System)] : [];
        // Four megabytes are more than such a page has.
        var http = new HttpClient { MaxResponseContentBufferSize = 4 << 20 };
        return Board(services, [.. ofPhones, .. ofClients, new JobWatch(services.GetRequiredService<JobBook>(), TimeProvider.System), .. settings.Monitor.Values.Select(v => new ValueWatch(v, http))], OfWebsites, null);
    }

    private static WatchBoard Board(IServiceProvider services, IEnumerable<IWatch> watches, Func<IEnumerable<IWatch>> moving, Func<IReadOnlyList<string>>? stopped)
    {
        var board = new WatchBoard(watches, TimeProvider.System, stopped);
        board.Move(moving());
        if (stopped is null) services.GetRequiredService<JobBook>().Changed += board.Refresh;
        services.GetRequiredService<WatchedList>().Changed += () => board.Move(moving());
        // This is how Quibbon sees whether an action helped.
        services.GetRequiredService<Harness>().Acted += board.Refresh;
        services.GetRequiredService<ServerChanges>().Undone += board.Refresh;
        if (stopped is not null && TestsHardening(services.GetRequiredService<Settings>())) services.GetRequiredService<Hardening>().Checked += board.Refresh;
        return board;
    }

    private static IReadOnlyList<string> SqlInstances(Settings settings) => settings.Monitor.SqlServer.Enabled ? SqlServer.Instances() : [];

    private static bool WatchesSecurity(Settings settings) => settings.Monitor.Security.Enabled;

    private static bool TestsHardening(Settings settings) => settings.Monitor.Hardening.Enabled;

    private static async Task<FoundHere> LookAsync(IServiceProvider services, CancellationToken cancellation)
    {
        var found = await new ServerScan(services.GetRequiredService<IProcessRunner>(), services.GetRequiredService<DockerClient>()).LookAsync(cancellation);
        return found with
        {
            WebLogs = await services.GetRequiredService<WebLogFinder>().FindAsync(found.Services, cancellation),
            AttackGuard = found.Services.Intersect(SetupCommand.AttackGuards).FirstOrDefault() ?? "",
        };
    }

    private static bool WatchesUnits(Settings settings) => OperatingSystem.IsLinux() && settings.Monitor.System is { Enabled: true, FailedUnits: true } && FailedUnitsWatch.HasSystemd;

    private static bool WatchesWindowsFailures(Settings settings) => OperatingSystem.IsWindows() && settings.Monitor.System is { Enabled: true, FailedUnits: true };

    public static void Add(IServiceCollection services, Settings settings, string data)
    {
        services.AddSingleton(settings).AddSingleton(TimeProvider.System);
        // At once, before anything reads what is watched.
        services.AddSingleton(new WatchedList(settings, Path.Combine(data, "watched.json")));
        services.AddSingleton(p => new WatchedKeeper(settings, p.GetRequiredService<WatchedList>(), p.GetRequiredService<IServiceManager>(),
            c => LookAsync(p, c), p.GetRequiredService<AuditLog>().Write, (use, c) => KitParts.TryAsync(use, p.GetRequiredService<KitRunner>(), c), p.GetRequiredService<RestoreTests>()));
        services.AddSingleton(p => new RestoreTests(settings, p.GetRequiredService<DockerClient>(), TimeProvider.System, Path.Combine(data, "restores.json"), p.GetRequiredService<AuditLog>().Write));
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton(new DockerClient(DockerClient.CreateClient())).AddSingleton<LogReader>();
        services.AddSingleton<IServiceManager>(p => new ServicesAndContainers(SystemServices(p.GetRequiredService<IProcessRunner>()), new DockerContainers(p.GetRequiredService<DockerClient>())));
        services.AddSingleton<KitRunner>().AddSingleton<FreeRunner>().AddSingleton<AptPackages>().AddSingleton<ServiceReloader>();
        services.AddSingleton<WindowsShell>().AddSingleton<WindowsUpdates>().AddSingleton<WindowsFailures>().AddSingleton<SqlServer>();
        services.AddSingleton(p => ActivatorUtilities.CreateInstance<StoppedServices>(p, Path.Combine(data, "stopped.json")));
        services.AddSingleton(p => ActivatorUtilities.CreateInstance<ServerChanges>(p, Path.Combine(data, "changes.json"), OperatingSystem.IsWindows()));
        services.AddSingleton(new KnownAccess(Path.Combine(data, "access.json"))).AddSingleton<SecurityWatch>();
        services.AddSingleton(p => ActivatorUtilities.CreateInstance<AccessReader>(p, ""));
        services.AddSingleton(p => new WindowsAccess(p.GetRequiredService<WindowsShell>())).AddSingleton<IAccess>(p => OperatingSystem.IsWindows() ? p.GetRequiredService<WindowsAccess>() : p.GetRequiredService<AccessReader>());
        services.AddSingleton<IHardeningChecks>(p => OperatingSystem.IsWindows() ? ActivatorUtilities.CreateInstance<WindowsHardeningChecks>(p) : ActivatorUtilities.CreateInstance<HardeningChecks>(p, ""));
        services.AddSingleton(p => new Hardening(p.GetRequiredService<IHardeningChecks>(), settings.Monitor.Hardening, p.GetRequiredService<ServerChanges>(), TimeProvider.System, Path.Combine(data, "hardening.json")));
        services.AddSingleton(new AuditLog(Path.Combine(data, "audit.jsonl"), TimeProvider.System)).AddSingleton(p => ActivatorUtilities.CreateInstance<OwnerDesk>(p, Path.Combine(data, "people.json")));

        // What can never be used with these settings is not registered; the rest says itself whether it has anything to act on. To add your own kind of action, register another IServerAction here.
        services.AddSingleton(settings.Harness).AddSingleton(settings.Harness.Firewall).AddSingleton(new NeverBlock(settings.Harness.Firewall.NeverBlock));
        services.AddSingleton<IServerAction, RestartServiceAction>();
        if (settings.Harness.Cleanup.Count > 0) services.AddSingleton<IServerAction, CleanDiskAction>();
        if (settings.Harness.AppSettings.Count > 0)
            services.AddSingleton<IServerAction>(p => ActivatorUtilities.CreateInstance<ChangeAppSettingAction>(p, Path.Combine(data, "backups")));
        foreach (var custom in settings.Harness.Custom) services.AddSingleton<IServerAction>(p => new CustomCommandAction(custom, p.GetRequiredService<IProcessRunner>()));
        services.AddSingleton<IFirewall>(p => OperatingSystem.IsWindows() ? new WindowsFirewall(p.GetRequiredService<IProcessRunner>()) : new IptablesFirewall(p.GetRequiredService<IProcessRunner>()));
        services.AddSingleton(p => ActivatorUtilities.CreateInstance<BlockList>(p, Path.Combine(data, "blocks.json")));
        if (settings.Harness.Firewall.Enabled) services.AddSingleton<IServerAction, BlockAddressAction>().AddSingleton<IServerAction, BlockRangeAction>();
        AddMoreActions(services, settings);
        services.AddSingleton<Harness>().AddSingleton<AttackReader>().AddSingleton<WebLogFinder>();
        services.AddSingleton(p => new Timeline(EventSources(p, settings), Directory.CreateDirectory(Path.Combine(data, "timeline")).FullName, TimeProvider.System,
            m => p.GetRequiredService<ILogger<Timeline>>().LogWarning("Some changes on this server are not known. {Problem}", m)));
        services.AddSingleton(p => Board(p, Watches(p, settings, data), () => MovingWatches(p, settings, data), () => p.GetRequiredService<StoppedServices>().Names));
    }

    /// <summary>Both the service and the helper decide this by the same settings and the same programs, so that they know the same actions.</summary>
    private static void AddMoreActions(IServiceCollection services, Settings settings)
    {
        services.AddSingleton(settings.Harness.Reboot).AddSingleton(settings.Harness.AnyCommand);
        services.AddSingleton<IServerAction, UpdateContainerAction>();
        services.AddSingleton<IServerAction, StartServiceAction>().AddSingleton<IServerAction, StopServiceAction>().AddSingleton<IServerAction, ReloadServiceAction>();
        if (WatchesUnits(settings)) services.AddSingleton<IServerAction, RestartFailedUnitAction>();
        if (WatchesWindowsFailures(settings)) services.AddSingleton<IServerAction, StartFailedOnWindowsAction>();
        if (AptPackages.IsUsed) services.AddSingleton<IServerAction, InstallSecurityUpdatesAction>();
        if (OperatingSystem.IsWindows()) services.AddSingleton<IServerAction, InstallWindowsUpdatesAction>();
        if (Iis.IsHere) services.AddSingleton<IServerAction>(p => new RestartAppPoolAction(p.GetRequiredService<IProcessRunner>()));
        if (RenewCertificateAction.Certbot is not null)
            services.AddSingleton<IServerAction>(p => ActivatorUtilities.CreateInstance<RenewCertificateAction>(p, "/etc/letsencrypt/live"));
        if (RunBackupAction.Choices(settings).Count > 0) services.AddSingleton<IServerAction, RunBackupAction>();
        if (!OperatingSystem.IsWindows()) services.AddSingleton<IServerAction, TrimContainerLogAction>();
        if (WatchesSecurity(settings))
        {
            services.AddSingleton<IServerAction, AcceptChangeAction>().AddSingleton<IServerAction, LockAccountAction>();
            if (settings.Harness.Firewall.Enabled) services.AddSingleton<IServerAction, ClosePortAction>();
            if (!OperatingSystem.IsWindows()) services.AddSingleton<IServerAction, DisableKeyAction>().AddSingleton<IServerAction, EndSessionAction>().AddSingleton<IServerAction, IsolateContainerAction>();
        }

        if (TestsHardening(settings)) services.AddSingleton<IServerAction, AcceptFindingAction>();
        services.AddSingleton<IServerAction, EndProcessAction>().AddSingleton<IServerAction, RebootServerAction>();

        var actions = settings.KitPlaces.SelectMany(p => p.Kit.Actions.Where(a => p.Has(a.Name)).Select(a => KitParts.NameOf(p.Kit, a.Name))).Distinct();
        foreach (var name in actions) services.AddSingleton<IServerAction>(p => KitParts.Actions(settings, p.GetRequiredService<KitRunner>()).First(a => a.Name == name));

        services.AddSingleton(p => new Terminals(settings.Terminal, p.GetRequiredService<IProcessRunner>(), p.GetRequiredService<AuditLog>(), p.GetRequiredService<TimeProvider>()));

        // Last in the list, because everything else is better.
        if (settings.Harness.AnyCommand.Enabled) services.AddSingleton<IServerAction, AnyCommandAction>();
    }

    public static IServiceManager SystemServices(IProcessRunner runner) => OperatingSystem.IsWindows() ? new WindowsServiceManager() : new SystemdServiceManager(runner);

    private static T Create<T>(IServiceProvider services) => ActivatorUtilities.CreateInstance<T>(services);
}

/// <summary>Puts firewall blocks back after a start and ends them on time. The same for services that were stopped for some hours.</summary>
public sealed class BlockService(BlockList blocks, StoppedServices stopped, ServerChanges changes, ILogger<BlockService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await blocks.RestoreAsync(stoppingToken);
        await changes.RestoreAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await blocks.RemoveExpiredAsync(stoppingToken);
                await stopped.CheckAsync(stoppingToken);
                await changes.ForgetOldAsync(stoppingToken);
            }
            catch (IOException e)
            {
                logger.LogError(e, "The lists of blocks and stopped services could not be updated");
            }
        }
    }
}

/// <summary>Looks every minute what changed on the server.</summary>
public sealed class TimelineService : BackgroundService
{
    private readonly Timeline _timeline;
    private readonly ILogger<TimelineService> _logger;

    public TimelineService(Timeline timeline, Harness harness, ILogger<TimelineService> logger)
    {
        (_timeline, _logger) = (timeline, logger);
        harness.Ended += (preview, by, result) =>
            timeline.Add([new ServerEvent(DateTimeOffset.UtcNow, EventKind.Action, $"Quibbon {(result.Succeeded ? "did" : "tried without success")}: {Text.OneLine(preview, 200).TrimEnd('.')}") { Items = [$"approved by {by}"] }]);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await _timeline.LookAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "What changed on the server could not be read");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Restores backups for a test when it is time. That is no repair, so it also happens in a dry run.</summary>
public sealed class RestoreService(RestoreTests tests, ILogger<RestoreService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // After a start of the server, everything else is more important.
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                await tests.RunDueAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "A backup could not be tested");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

public sealed class HelperService(IHelperListener listener, Settings settings, IServiceProvider services, Harness harness, BlockList blocks, IServiceManager manager, AttackReader attacks, WatchBoard watches, ServerChanges changes, WatchedKeeper watched, Timeline timeline, Terminals terminals, OwnerDesk owners, ILogger<HelperService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("The helper is ready. Actions: {Mode}.", settings.Harness.DryRun ? "dry run, nothing is changed" : "live");
        var server = new HelperServer(settings, ServerParts.Catalog(services, settings, p => p), harness, blocks, manager, attacks, watches, changes, watched, e => logger.LogError(e, "A request failed"), timeline, terminals, owners);
        await server.RunAsync(listener, stoppingToken);
    }
}
