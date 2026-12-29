using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Actions;

public enum ActionMode
{
    Ask,
    Auto,
    Off,
}

public sealed record ActionResult(bool Succeeded, string Message)
{
    /// <summary>When its effect can be judged, if that is later. A reboot happens at night.</summary>
    public DateTimeOffset? DoneAt { get; init; }
}

/// <summary>The harness, in this process or behind the helper.</summary>
public interface IHarness
{
    bool DryRun { get; }

    /// <summary>The actions that are switched on. Those that are off do not exist for the LLM.</summary>
    IReadOnlyList<IServerAction> Available { get; }

    ActionMode Mode(string action);

    /// <summary>Every action that a mode can be chosen for, also those that are off.</summary>
    IReadOnlyList<ActionChoice> Choices => [];

    /// <summary>Chooses the mode of an action, in place of the one in the settings file.</summary>
    /// <exception cref="RejectedException">There is no such action, or it cannot have this mode.</exception>
    void Choose(string action, ActionMode mode, string by) => throw new RejectedException("The modes cannot be changed here.");

    /// <summary>True when the action may run now without a person, which also uses up one of the automatic runs of this hour.</summary>
    bool TryTakeAutomaticRun(string action, IReadOnlyDictionary<string, string> arguments);

    /// <summary>Validates a request and describes it. Changes nothing.</summary>
    /// <exception cref="RejectedException">There is no such action, it is off, or the arguments are not allowed.</exception>
    Task<ActionPreview> PlanAsync(string name, IReadOnlyDictionary<string, string> arguments, ActionContext context, CancellationToken cancellation);

    /// <summary>Checks the request again and runs it. The plan must still be the one that was approved.</summary>
    /// <param name="approvedPreview">What the person (or the automatic mode) agreed to.</param>
    Task<ActionResult> ExecuteAsync(string name, IReadOnlyDictionary<string, string> arguments, string approvedPreview, ActionContext context, string approvedBy, CancellationToken cancellation);
}

/// <summary>
/// The only way anything on the server gets changed. It knows a closed list of actions, checks every request against the settings,
/// runs one action at a time, and writes each request and result to the audit log. The LLM has no reference to it that could
/// execute something: it can only name an action, which <see cref="PlanAsync"/> then accepts or rejects.
/// </summary>
public sealed class Harness(IEnumerable<IServerAction> actions, HarnessSettings settings, AuditLog audit, TimeProvider clock, ActionModes? chosen = null) : IHarness, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _automatic = [];
    private readonly List<IServerAction> _all = CheckNames(actions);

    public void Dispose() => _gate.Dispose();

    /// <summary>An action ran, so what was measured before may no longer be true.</summary>
    public event Action? Acted;

    /// <summary>An action ended that was really run: what it was, who approved it, and how it went.</summary>
    public event Action<string, string, ActionResult>? Ended;

    /// <summary>Says so for an action that ran in another process.</summary>
    internal void HasActed() => Acted?.Invoke();

    public bool DryRun => settings.DryRun;

    public IReadOnlyList<IServerAction> Available => _all.Where(a => a.IsOffered && Mode(a.Name) != ActionMode.Off).ToList();

    public IReadOnlyList<ActionChoice> Choices => _all.Where(a => a.IsOffered).Select(a => new ActionChoice(a.Name, a.Description, Mode(a.Name), a.AlwaysAsks, IsFixed(a.Name))).ToList();

    public void Choose(string action, ActionMode mode, string by)
    {
        if (chosen is null || !settings.ChangeOnDashboard) throw new RejectedException("The settings of this server say that the modes can only be changed there (harness.changeOnDashboard).");
        if (_all.Find(a => a.Name == action && a.IsOffered) is not { } known) throw new RejectedException($"There is no action '{Text.OneLine(action, 60)}'.");
        if (IsFixed(action)) throw new RejectedException($"The settings file switches {action} off (harness.modes). It can only be switched on there.");
        if (mode == ActionMode.Auto && known.AlwaysAsks) throw new RejectedException($"{action} cannot run by itself. A person has to approve it each time.");
        // Written first, so that no mode counts without a trace.
        audit.Write("mode_changed", new { by, action, from = NameOf(Mode(action)), to = NameOf(mode) });
        chosen.Set(action, NameOf(mode));
    }

    private bool IsFixed(string action) => chosen is null || !settings.ChangeOnDashboard || settings.Modes.GetValueOrDefault(action) == "off";

    private static string NameOf(ActionMode mode) => mode switch
    {
        ActionMode.Auto => "auto",
        ActionMode.Off => "off",
        _ => "ask",
    };

    public ActionMode Mode(string action) => ((IsFixed(action) ? null : chosen!.Of(action)) ?? settings.Modes.GetValueOrDefault(action)) switch
    {
        "auto" => _all.Find(a => a.Name == action) is { AlwaysAsks: true } ? ActionMode.Ask : ActionMode.Auto,
        "off" => ActionMode.Off,
        _ => ActionMode.Ask,
    };

    async Task<ActionPreview> IHarness.PlanAsync(string name, IReadOnlyDictionary<string, string> arguments, ActionContext context, CancellationToken cancellation) =>
        await PlanAsync(name, arguments, context, cancellation);

    /// <inheritdoc cref="IHarness.PlanAsync"/>
    public async Task<ActionPlan> PlanAsync(string name, IReadOnlyDictionary<string, string> arguments, ActionContext context, CancellationToken cancellation)
    {
        var action = Available.FirstOrDefault(a => a.Name == name)
            ?? throw new RejectedException($"There is no action '{Text.OneLine(name, 60)}'. Actions: {string.Join(", ", Available.Select(a => a.Name))}.");
        try
        {
            return await action.PlanAsync(Arguments.Check(action.Parameters, arguments), context, cancellation);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ProcessFailedException)
        {
            throw new RejectedException($"The action cannot be prepared: {e.Message}");
        }
    }

    public bool TryTakeAutomaticRun(string action, IReadOnlyDictionary<string, string> arguments)
    {
        if (DryRun || Mode(action) != ActionMode.Auto || _all.Find(a => a.Name == action)?.AlwaysAsksFor(arguments) == true) return false;
        var now = clock.GetUtcNow();
        lock (_automatic)
        {
            while (_automatic.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromHours(1)) _automatic.Dequeue();
            if (_automatic.Count >= settings.MaxAutoPerHour) return false;
            _automatic.Enqueue(now);
            return true;
        }
    }

    public async Task<ActionResult> ExecuteAsync(string name, IReadOnlyDictionary<string, string> arguments, string approvedPreview, ActionContext context, string approvedBy, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            ActionResult result;
            var isRun = false;
            try
            {
                var plan = await PlanAsync(name, arguments, context, cancellation);
                if (plan.Preview != approvedPreview)
                {
                    result = new ActionResult(false, "Not run: the server changed since this was approved, so it would now do something else. Investigate again for a fresh proposal.");
                }
                else if (DryRun && !_all.Exists(a => a.Name == name && a.OnlyRemembers))
                {
                    result = new ActionResult(true, "Dry run: nothing was changed.");
                }
                else
                {
                    isRun = true;
                    audit.Write("action_started", new { name, arguments, approvedBy, preview = plan.Preview });
                    try
                    {
                        result = new ActionResult(true, await plan.ExecuteAsync(cancellation)) { DoneAt = plan.DoneAt?.Invoke() };
                    }
                    finally
                    {
                        Acted?.Invoke();
                    }
                }
            }
            catch (RejectedException e)
            {
                result = new ActionResult(false, $"Not run: {e.Message}");
            }
            catch (Exception e) when (e is ActionFailedException or ProcessFailedException or IOException or UnauthorizedAccessException)
            {
                result = new ActionResult(false, e.Message);
            }

            audit.Write("action_finished", new { name, arguments, approvedBy, DryRun, result.Succeeded, result.Message });
            if (isRun) Ended?.Invoke(approvedPreview, approvedBy, result);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static List<IServerAction> CheckNames(IEnumerable<IServerAction> actions)
    {
        var all = actions.ToList();
        if (all.GroupBy(a => a.Name).FirstOrDefault(g => g.Count() > 1) is { } twice) throw new InvalidOperationException($"Two actions are named {twice.Key}.");
        return all;
    }
}
