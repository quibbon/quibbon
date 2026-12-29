using Quibbon.Platform;

namespace Quibbon.Actions;

/// <summary>What an administrator can choose for one action on the dashboard.</summary>
/// <param name="AlwaysAsks">It can be switched off, but never run by itself.</param>
/// <param name="IsFixed">The settings file decides it, so the dashboard cannot.</param>
public sealed record ActionChoice(string Name, string Description, ActionMode Mode, bool AlwaysAsks, bool IsFixed);

/// <summary>
/// The modes that were chosen on the dashboard, in place of those in <see cref="HarnessSettings.Modes"/>. What the settings file switches off
/// stays off. Only the service knows them, because it is also the one that passes on what a person approved.
/// </summary>
/// <param name="path">Null: nothing is kept.</param>
public sealed class ActionModes(string? path)
{
    private sealed record Kept(Dictionary<string, string>? Modes);

    private readonly Lock _lock = new();

    // Replaced as a whole, because others may be reading it.
    private volatile Dictionary<string, string> _chosen = path is not null && OwnFile.Read<Kept>(path) is { Modes: { } modes } ? new(modes, StringComparer.Ordinal) : new(StringComparer.Ordinal);

    /// <returns>Null when nobody chose one.</returns>
    public string? Of(string action) => _chosen.GetValueOrDefault(action);

    internal void Set(string action, string mode)
    {
        lock (_lock)
        {
            var next = new Dictionary<string, string>(_chosen, StringComparer.Ordinal) { [action] = mode };
            if (path is not null) OwnFile.Write(path, new Kept(next));
            _chosen = next;
        }
    }
}
