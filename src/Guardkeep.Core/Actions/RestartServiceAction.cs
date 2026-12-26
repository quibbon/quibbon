using Guardkeep.Platform;

namespace Guardkeep.Actions;

public sealed class RestartServiceAction(Settings settings, IServiceManager services) : IServerAction
{
    public string Name => "restart_service";
    public string Description => "Restarts a service or container, or starts it when it is stopped.";
    public bool IsOffered => settings.Monitor.Services.Count > 0;
    public bool AlwaysAsksFor(IReadOnlyDictionary<string, string> arguments) => settings.Monitor.IsAddedService(arguments.GetValueOrDefault("service", ""));
    public bool IsRepeatable => true;
    public IReadOnlyList<Parameter> Parameters => [new("service", "The service", settings.Monitor.Services)];

    public Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var service = arguments["service"];
        return Task.FromResult(new ActionPlan($"Restart the {ServiceNames.Describe(service)}, or start it if it is stopped.", async token =>
        {
            await services.RestartAsync(service, token);
            return $"{ServiceNames.Plain(service)} was restarted and is running.";
        }));
    }
}
