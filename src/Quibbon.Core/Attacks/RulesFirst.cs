using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Attacks;

/// <summary>Whether attackers who surely got nothing are explained by the rules, without the LLM. On until somebody switches it off for this server.</summary>
/// <param name="path">Null: nothing is kept.</param>
public sealed class RulesFirst(string? path)
{
    private sealed record Kept(bool IsOn);

    private readonly Lock _lock = new();
    private bool _isOn = path is null || OwnFile.Read<Kept>(path) is not { IsOn: false };

    public bool IsOn
    {
        get
        {
            lock (_lock) return _isOn;
        }
    }

    public void Switch(bool on)
    {
        lock (_lock)
        {
            if (path is not null) OwnFile.Write(path, new Kept(on));
            _isOn = on;
        }
    }
}

/// <summary>An attack in which the attacker surely got nothing, so there is nothing to find out.</summary>
/// <param name="Source">An address or a network.</param>
/// <param name="What">As in <see cref="Attack"/>, so without anything that a stranger wrote.</param>
/// <param name="Neighbours">Other addresses of the same range that attack too.</param>
/// <param name="IsWorthBlocking">Not for a handful of attempts, and not for an address that many share.</param>
public sealed record KnownAttack(string Source, string What, IReadOnlyList<string> Neighbours, bool IsWorthBlocking)
{
    /// <summary>What the LLM would say, in the words of the rules.</summary>
    public Diagnosis Explain()
    {
        var isWeb = What.Contains("website", StringComparison.Ordinal);
        var result = isWeb ? "It got nothing: every suspicious request failed, and nobody signed in to the server from there." : "It did not get in: every login from there failed.";
        var advice = !IsWorthBlocking ? "Nothing needs to be done."
            : Neighbours.Count > 0 ? $"{Neighbours.Count + 1} addresses of this range attack, so blocking the range makes more sense than blocking one address."
            : "Blocking it keeps your logs quieter, but nothing is urgent.";
        return new Diagnosis($"{Source} attacks this server: {What}. {result} {advice}",
            "Programs try this on every public server, all day long. The rules of Quibbon recognised it, so no AI was needed. The numbers are below, where the problem is described.", "low");
    }
}
