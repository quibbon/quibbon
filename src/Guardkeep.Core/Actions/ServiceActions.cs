using System.Text.Json;
using Guardkeep.Incidents;
using Guardkeep.Platform;
using Guardkeep.Probes;

namespace Guardkeep.Actions;

/// <summary>Services that were stopped on purpose, so that nobody is alarmed, and so that they start again on time.</summary>
public sealed class StoppedServices(IServiceManager services, string path, AuditLog audit, TimeProvider clock)
{
    private sealed record Stop(string Service, DateTimeOffset At, DateTimeOffset? Until);

    private readonly Lock _lock = new();
    private readonly List<Stop> _stops = File.Exists(path) ? JsonSerializer.Deserialize<List<Stop>>(File.ReadAllText(path)) ?? [] : [];

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_lock) return _stops.Select(s => s.Service).ToList();
        }
    }

    public async Task<DateTimeOffset?> StopAsync(string service, int hours, CancellationToken cancellation)
    {
        var now = clock.GetUtcNow();
        var until = hours > 0 ? now.AddHours(hours) : (DateTimeOffset?)null;
        // Written first: an alarm about it, or a service that stays down for good, would be worse than a note too many.
        Change(service, new Stop(service, now, until));
        try
        {
            await services.StopAsync(service, cancellation);
            return until;
        }
        catch
        {
            Change(service, null);
            throw;
        }
    }

    public void Forget(string service) => Change(service, null);

    /// <summary>Starts what has been stopped long enough, and forgets what somebody else started.</summary>
    public async Task CheckAsync(CancellationToken cancellation)
    {
        List<Stop> all;
        lock (_lock) all = [.. _stops];
        foreach (var stop in all)
        {
            try
            {
                // It takes a moment to stop.
                if (clock.GetUtcNow() - stop.At > TimeSpan.FromMinutes(3) && await services.GetStateAsync(stop.Service, cancellation) is ServiceState.Running or ServiceState.NotFound) Forget(stop.Service);
                else if (stop.Until <= clock.GetUtcNow())
                {
                    // Forgotten in any case: when it does not start, the rules find a service that is stopped.
                    Forget(stop.Service);
                    await services.RestartAsync(stop.Service, cancellation);
                    audit.Write("started_again", new { stop.Service });
                }
            }
            catch (ProcessFailedException e)
            {
                audit.Write("start_again_failed", new { stop.Service, e.Message });
            }
        }
    }

    private void Change(string service, Stop? stop)
    {
        lock (_lock)
        {
            if (_stops.RemoveAll(s => s.Service == service) == 0 && stop is null) return;
            if (stop is not null) _stops.Add(stop);
            AtomicFile.Write(path, JsonSerializer.Serialize(_stops));
        }
    }
}

public sealed class StopServiceAction(Settings settings, StoppedServices stopped) : IServerAction
{
    private const int MaxHours = 168;

    /// <summary>Without these, nobody gets in to start anything again.</summary>
    private static readonly string[] Needed = ["ssh", "sshd", "docker", "containerd", "guardkeep", "guardkeep-helper", "tailscaled"];

    /// <summary>Not what was added on the dashboard: whoever gets in there could otherwise stop anything.</summary>
    public static IReadOnlyList<string> Choices(Settings settings) => settings.Monitor.Services.Where(s => !Needed.Contains(s) && !settings.Monitor.IsAddedService(s)).ToList();

    public string Name => "stop_service";
    public string Description => "Stops a service or container on purpose, for some hours or until somebody starts it. Meanwhile there is no alarm about it.";
    public bool IsOffered => Choices(settings).Count > 0;
    public bool AlwaysAsks => true;
    public IReadOnlyList<Parameter> Parameters => [new("service", "The service", Choices(settings)), new("hours", $"After how many hours it starts again, 1 to {MaxHours}. Without it, it stays stopped.", Required: false)];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var (service, hours) = (arguments["service"], arguments.Number("hours", 0, 1, MaxHours));
        var name = ServiceNames.Plain(service);
        return Task.FromResult(new ActionPlan($"Stop the {ServiceNames.Describe(service)}{(hours > 0 ? $" and start it again after {hours} hour{(hours == 1 ? "" : "s")}" : ". It stays stopped until somebody starts it")}.", async token =>
        {
            var until = await stopped.StopAsync(service, hours, token);
            return $"{name} is stopped{(until is { } time ? $" until {TimeZoneInfo.ConvertTime(time, TimeZoneInfo.Local):yyyy-MM-dd HH:mm}, server time" : "")}. start_service starts it again.";
        }));
    }
}

public sealed class StartServiceAction(Settings settings, IServiceManager services, StoppedServices stopped) : IServerAction
{
    public string Name => "start_service";
    public string Description => "Starts a service or container that is stopped, also one that stop_service stopped.";
    public bool IsOffered => settings.Monitor.Services.Count > 0;
    public bool AlwaysAsksFor(IReadOnlyDictionary<string, string> arguments) => settings.Monitor.IsAddedService(arguments.GetValueOrDefault("service", ""));
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("service", "The service", settings.Monitor.Services)];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var service = arguments["service"];
        if (await services.GetStateAsync(service, cancellation) is ServiceState.Running) throw new RejectedException($"{ServiceNames.Plain(service)} is already running.");
        return new ActionPlan($"Start the {ServiceNames.Describe(service)}.", async token =>
        {
            await services.RestartAsync(service, token);
            stopped.Forget(service);
            return $"{ServiceNames.Plain(service)} is running.";
        });
    }
}

/// <summary>For the services that nobody listed, but only while systemd reports them as failed.</summary>
public sealed class RestartFailedUnitAction(IProcessRunner runner, IServiceManager services) : IServerAction
{
    public string Name => "restart_failed_unit";
    public string Description => "Starts a service or scheduled job again that systemd reports as failed.";
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("unit", "The failed unit, with its ending, such as backup.service")];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var unit = arguments["unit"];
        await FailedUnitProbe.RequireFailedAsync(runner, unit, cancellation);
        return new ActionPlan($"Start the failed unit {unit} again.", async token =>
        {
            var result = await runner.RunAsync("systemctl", ["restart", "--", unit], TimeSpan.FromMinutes(5), token);
            if (result.ExitCode != 0) throw new ActionFailedException($"{unit} failed again: {result.Combined}");
            // A job is over when it is done, so only a failure says something.
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            if ((await runner.RunAsync("systemctl", ["is-failed", "--", unit], TimeSpan.FromSeconds(10), token)).ExitCode == 0) throw new ActionFailedException($"{unit} was started but failed again.");
            return $"{unit} was started and is {(await services.GetStateAsync(unit, token) == ServiceState.Running ? "running" : "done")}.";
        });
    }
}

/// <summary>Has a web server read its configuration again. Visitors do not notice, and a configuration with mistakes is refused before.</summary>
public sealed class ReloadServiceAction(Settings settings, ServiceReloader reloader) : IServerAction
{
    public static IReadOnlyList<string> Choices(Settings settings) => settings.Monitor.Services.Where(ServiceReloader.CanReload).ToList();

    public string Name => "reload_service";
    public string Description => "Has a web server read its configuration and certificates again, without an interruption. The configuration is tested first.";
    public bool IsOffered => Choices(settings).Count > 0;
    public bool AlwaysAsksFor(IReadOnlyDictionary<string, string> arguments) => settings.Monitor.IsAddedService(arguments.GetValueOrDefault("service", ""));
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("service", "The web server", Choices(settings))];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var service = arguments["service"];
        await reloader.TestAsync(service, cancellation);
        return new ActionPlan($"Test the configuration of the {ServiceNames.Describe(service)}, then reload it without an interruption.", async token =>
        {
            await reloader.ReloadAsync(service, token);
            return $"{ServiceNames.Plain(service)} has read its configuration again.";
        });
    }
}

/// <summary>Knows how web servers test and reload their configuration, on the server and in a container.</summary>
public sealed class ServiceReloader(IProcessRunner runner, DockerClient docker)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private static readonly string[] CaddyFile = ["--config", "/etc/caddy/Caddyfile"];

    private sealed record Way(string Program, IReadOnlyList<string> Test, IReadOnlyList<string> ReloadInContainer);

    private static readonly Way[] Ways =
    [
        new("nginx", ["nginx", "-t"], ["nginx", "-s", "reload"]),
        new("apache2", ["apache2ctl", "configtest"], ["apache2ctl", "graceful"]),
        new("httpd", ["httpd", "-t"], ["httpd", "-k", "graceful"]),
        new("caddy", ["caddy", "validate", .. CaddyFile], ["caddy", "reload", .. CaddyFile]),
    ];

    /// <summary>
    /// A container is known by a part of its name, such as <c>shop-nginx-1</c>. A service has the name of the program: one like
    /// <c>shop-nginx-logs</c> only has to do with it.
    /// </summary>
    private static Way? For(string service) => Array.Find(Ways, w => ServiceNames.IsContainer(service) ? ServiceNames.Plain(service).Split('-', '_', '.').Contains(w.Program) : service == w.Program || service == w.Program + ".service");

    public static bool CanReload(string service) => !OperatingSystem.IsWindows() && For(service) is not null;

    /// <returns>What the web server says about its configuration. The exit code 0 means that it is fine.</returns>
    public Task<ProcessResult> TryAsync(string service, CancellationToken cancellation) => RunAsync(service, For(service)!.Test, cancellation);

    /// <exception cref="RejectedException">The configuration has mistakes.</exception>
    public async Task TestAsync(string service, CancellationToken cancellation)
    {
        var result = await TryAsync(service, cancellation);
        if (result.ExitCode != 0) throw new RejectedException($"The configuration of {ServiceNames.Plain(service)} has mistakes, so it is not reloaded: {Text.Truncate(result.Combined, 800)}");
    }

    /// <exception cref="ProcessFailedException">It did not work.</exception>
    public async Task ReloadAsync(string service, CancellationToken cancellation)
    {
        var result = ServiceNames.IsContainer(service) ? await RunAsync(service, For(service)!.ReloadInContainer, cancellation) : await runner.RunAsync("systemctl", ["reload", "--", service], Timeout, cancellation);
        if (result.ExitCode != 0) throw new ProcessFailedException($"{ServiceNames.Plain(service)} could not be reloaded: {result.Combined}");
    }

    private Task<ProcessResult> RunAsync(string service, IReadOnlyList<string> command, CancellationToken cancellation) => ServiceNames.IsContainer(service)
        ? docker.RunAsync(ServiceNames.Plain(service), "", command, Timeout, cancellation)
        : runner.RunAsync(command[0], command.Skip(1).ToList(), Timeout, cancellation);
}
