namespace Guardkeep.Actions;

/// <summary>
/// One kind of change Guardkeep can make to the server. These are the only changes that exist: the LLM picks one by name and fills in
/// its parameters, and everything else is decided here, in code and settings. To add a kind of change, write a
/// kit, add a <see cref="CustomAction"/> to the settings, or implement this interface and register it.
/// </summary>
public interface IServerAction
{
    string Name { get; }
    string Description { get; }
    IReadOnlyList<Parameter> Parameters { get; }

    /// <summary>False while there is nothing here that it could act on.</summary>
    bool IsOffered => true;

    /// <summary>Whether a person has to approve every run, whatever the modes say.</summary>
    bool AlwaysAsks => false;

    /// <summary>The same for some targets only: what was added on the dashboard never runs on its own.</summary>
    bool AlwaysAsksFor(IReadOnlyDictionary<string, string> arguments) => AlwaysAsks;

    /// <summary>With the same arguments it means the same another day, so it can be offered again because it helped before.</summary>
    bool IsRepeatable => false;

    /// <summary>It only changes what Guardkeep remembers, so it also works in a dry run.</summary>
    bool OnlyRemembers => false;

    /// <summary>
    /// Validates the request against the settings and says exactly what would happen. It must not change anything. It is called when
    /// the LLM proposes the action, and again right before it runs, because the server may have changed in between.
    /// </summary>
    /// <exception cref="RejectedException">The request is not allowed.</exception>
    Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation);
}

/// <param name="Evidence">Everything the checks returned in this incident. An action can insist that a value was really seen.</param>
public sealed record ActionContext(IReadOnlyList<string> Evidence);

/// <param name="Preview">What will be done, in full, for the person who approves it.</param>
public record ActionPreview(string Preview)
{
    /// <summary>Extra information that may change until it runs, such as how much space it would free.</summary>
    public string Estimate { get; init; } = "";
}

/// <param name="Preview">What will be done, in full, for the person who approves it.</param>
/// <param name="ExecuteAsync">Does it and returns what happened. Throws <see cref="ActionFailedException"/> when it did not work.</param>
public sealed record ActionPlan(string Preview, Func<CancellationToken, Task<string>> ExecuteAsync) : ActionPreview(Preview)
{
    /// <summary>When what it started will be over, if that is not at once.</summary>
    public Func<DateTimeOffset?>? DoneAt { get; init; }
}

public sealed class ActionFailedException(string message) : Exception(message);
