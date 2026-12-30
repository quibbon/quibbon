using Quibbon.Incidents;
using Quibbon.Platform;

namespace Quibbon.Attacks;

/// <summary>What the rules explain without the LLM: attackers who surely got nothing, and websites that are down. Each is on until somebody switches it off for this server.</summary>
/// <param name="path">Null: nothing is kept.</param>
public sealed class RulesFirst(string? path)
{
    private sealed record Kept(bool IsOn, bool ForWebsites = true);

    private readonly Lock _lock = new();
    private Kept _kept = path is null ? new Kept(true) : OwnFile.Read<Kept>(path) ?? new Kept(true);

    public bool IsOn
    {
        get
        {
            lock (_lock) return _kept.IsOn;
        }
    }

    /// <summary>Also whether the LLM waits a while for a website to come back.</summary>
    public bool IsOnForWebsites
    {
        get
        {
            lock (_lock) return _kept.ForWebsites;
        }
    }

    public void Switch(bool on) => Keep(k => k with { IsOn = on });

    public void SwitchForWebsites(bool on) => Keep(k => k with { ForWebsites = on });

    private void Keep(Func<Kept, Kept> change)
    {
        lock (_lock)
        {
            var kept = change(_kept);
            if (path is not null) OwnFile.Write(path, kept);
            _kept = kept;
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
