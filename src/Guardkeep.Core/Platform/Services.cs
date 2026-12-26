using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Guardkeep.Platform;

public enum ServiceState
{
    Running,
    Stopped,
    Changing,
    NotFound,
    Unknown,

    /// <summary>A container that runs but fails its own health check.</summary>
    Unhealthy,

    /// <summary>Stopped on purpose, by an action of Guardkeep. That is not a problem.</summary>
    StoppedOnPurpose,
}

/// <summary>Names in <c>monitor.services</c>: a service of the operating system, or <c>docker:</c> and the name of a container.</summary>
public static class ServiceNames
{
    private const string Container = "docker:";

    public static bool IsContainer(string name) => name.StartsWith(Container, StringComparison.Ordinal);

    /// <summary>The name without <c>docker:</c>.</summary>
    public static string Plain(string name) => IsContainer(name) ? name[Container.Length..] : name;

    public static string OfContainer(string container) => Container + container;

    /// <summary>Such as "service nginx" or "container shop".</summary>
    public static string Describe(string name) => $"{(IsContainer(name) ? "container" : "service")} {Plain(name)}";

    /// <summary>Plain names only, so a name can never be read as an option or a path.</summary>
    public static bool IsValid(string name)
    {
        var plain = Plain(name);
        return plain.Length is > 0 and <= 256 && char.IsAsciiLetterOrDigit(plain[0])
            && plain.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' || (!IsContainer(name) && (c is '@' or '$' or ' ')));
    }
}

/// <summary>The operating system's service manager: systemd or the Windows service control manager.</summary>
public interface IServiceManager
{
    Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation);

    /// <summary>What the service manager says about the service, for a person or the LLM to read.</summary>
    Task<string> DescribeAsync(string service, CancellationToken cancellation);

    /// <summary>Stops the service if it runs, starts it, and waits until it runs.</summary>
    /// <exception cref="ProcessFailedException">It did not come up.</exception>
    Task RestartAsync(string service, CancellationToken cancellation);

    /// <exception cref="ProcessFailedException">It still runs.</exception>
    Task StopAsync(string service, CancellationToken cancellation);
}

public sealed class SystemdServiceManager(IProcessRunner runner) : IServiceManager
{
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(10);

    public async Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation)
    {
        var result = await runner.RunAsync("systemctl", ["show", "--property=LoadState,ActiveState", "--", service], Quick, cancellation);
        return Parse(result.Output);
    }

    internal static ServiceState Parse(string output)
    {
        var values = output.Split('\n', StringSplitOptions.TrimEntries).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        if (values.GetValueOrDefault("LoadState") == "not-found") return ServiceState.NotFound;
        return values.GetValueOrDefault("ActiveState") switch
        {
            "active" or "reloading" => ServiceState.Running,
            "inactive" or "failed" => ServiceState.Stopped,
            "activating" or "deactivating" => ServiceState.Changing,
            _ => ServiceState.Unknown,
        };
    }

    public async Task<string> DescribeAsync(string service, CancellationToken cancellation) =>
        (await runner.RunAsync("systemctl", ["status", "--no-pager", "--full", "--lines=20", "--", service], Quick, cancellation)).Combined;

    public async Task StopAsync(string service, CancellationToken cancellation)
    {
        var result = await runner.RunAsync("systemctl", ["stop", "--", service], TimeSpan.FromMinutes(2), cancellation);
        if (result.ExitCode != 0) throw new ProcessFailedException($"systemctl stop {service} failed: {result.Combined}");
    }

    public async Task RestartAsync(string service, CancellationToken cancellation)
    {
        var result = await runner.RunAsync("systemctl", ["restart", "--", service], TimeSpan.FromMinutes(2), cancellation);
        if (result.ExitCode != 0) throw new ProcessFailedException($"systemctl restart {service} failed: {result.Combined}");

        // A service that crashes right after starting is not a success.
        await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
        var state = await GetStateAsync(service, cancellation);
        if (state is not (ServiceState.Running or ServiceState.Changing)) throw new ProcessFailedException($"{service} was restarted but is now {state}.");
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsServiceManager : IServiceManager
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    public Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation) => Task.Run(() =>
    {
        try
        {
            using var controller = new ServiceController(service);
            return controller.Status switch
            {
                ServiceControllerStatus.Running => ServiceState.Running,
                ServiceControllerStatus.Stopped or ServiceControllerStatus.Paused => ServiceState.Stopped,
                _ => ServiceState.Changing,
            };
        }
        catch (InvalidOperationException e)
        {
            // 1060: the service does not exist. Anything else (access denied, for example) must not look like a missing service.
            return e.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 1060 } ? ServiceState.NotFound : ServiceState.Unknown;
        }
    }, cancellation);

    public Task<string> DescribeAsync(string service, CancellationToken cancellation) => Task.Run(() =>
    {
        try
        {
            using var controller = new ServiceController(service);
            return $"Name: {controller.ServiceName}\nDisplay name: {controller.DisplayName}\nStatus: {controller.Status}\nStart type: {controller.StartType}\n" +
                $"Depends on: {string.Join(", ", controller.ServicesDependedOn.Select(s => $"{s.ServiceName} ({s.Status})"))}";
        }
        catch (InvalidOperationException e)
        {
            return $"Cannot read the service {service}: {e.InnerException?.Message ?? e.Message}";
        }
    }, cancellation);

    public Task StopAsync(string service, CancellationToken cancellation) => ChangeAsync(service, start: false, cancellation);

    public Task RestartAsync(string service, CancellationToken cancellation) => ChangeAsync(service, start: true, cancellation);

    private static Task ChangeAsync(string service, bool start, CancellationToken cancellation) => Task.Run(() =>
    {
        var what = start ? "restart" : "stop";
        try
        {
            using var controller = new ServiceController(service);
            if (controller.Status != ServiceControllerStatus.Stopped)
            {
                // Services that depend on this one would be stopped too and not come back, so that is refused.
                var dependents = controller.DependentServices.Where(s => s.Status != ServiceControllerStatus.Stopped).Select(s => s.ServiceName).ToList();
                if (dependents.Count > 0) throw new ProcessFailedException($"Did not {what} {service}, because these running services depend on it: {string.Join(", ", dependents)}.");
                if (controller.Status != ServiceControllerStatus.StopPending) controller.Stop();
                controller.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
            }

            if (!start) return;
            cancellation.ThrowIfCancellationRequested();
            controller.Start();
            controller.WaitForStatus(ServiceControllerStatus.Running, Wait);
        }
        catch (InvalidOperationException e)
        {
            throw new ProcessFailedException($"Could not {what} {service}: {e.InnerException?.Message ?? e.Message}");
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            throw new ProcessFailedException($"{service} did not change state within {Wait.TotalSeconds:0} seconds.");
        }
    }, cancellation);
}
