using System.Globalization;

namespace Quibbon.Owners;

/// <summary>
/// Everybody whose passkey counts on the servers of one customer. An owner signs the whole list, so one signature is good for all of these servers, also for one
/// that is switched off at the moment. The hub keeps it and passes it on, and cannot change it.
/// </summary>
/// <param name="Team">Whose servers it is for. A server stays with the one that it began with.</param>
/// <param name="Version">Each list has a higher number than the one before. A server never goes back to a lower one, so nobody who was removed comes back with an old list.</param>
/// <param name="Text">One line for each passkey: <c>owner anna ID.KEY</c> or <c>approver max ID.KEY</c>. It is what the approval page shows, and what is signed.</param>
public sealed record PeopleList(string Team, int Version, string Text)
{
    public const int MostKeys = 200;

    /// <summary>A list may be so much newer than the one before. Otherwise a single signature could use up all numbers, and nobody could be removed any more.</summary>
    public const int MostAhead = 10_000;

    private const int LongestText = 200_000, LongestTeam = 64;
    private const string Kind = "quibbon-people-1", Owner = "owner", Approver = "approver";

    /// <param name="number">Made by the approval page, so that no two signatures are the same. <c>approve/approve.js</c> does the same with all of this.</param>
    public byte[] Challenge(string number) => Statement.Hash(Kind, Team, Version.ToString(CultureInfo.InvariantCulture), number, Text);

    public static string Write(IEnumerable<OwnerKey> keys) => string.Join('\n', keys.OrderBy(k => k.OnlyApproves).ThenBy(k => k.Name, StringComparer.Ordinal).ThenBy(k => k.Id, StringComparer.Ordinal)
        .Select(k => $"{(k.OnlyApproves ? Approver : Owner)} {k.Name} {k.Id}.{k.PublicKey}"));

    /// <summary>Somebody may have more than one passkey, and then the name is there more than once, always with the same role.</summary>
    /// <returns>Null when anything in it is not as it should be.</returns>
    public IReadOnlyList<OwnerKey>? Read()
    {
        if (Version < 1 || Team is not { Length: > 0 and <= LongestTeam } || !Team.All(char.IsAsciiLetterOrDigit) || Text is not { Length: > 0 and <= LongestText }) return null;
        var keys = new List<OwnerKey>();
        foreach (var line in Text.Split('\n'))
        {
            if (keys.Count == MostKeys || line.Split(' ') is not [Owner or Approver, var name, var key] || OwnerKey.Parse($"{name}={key}") is not { } read || $"{read.Id}.{read.PublicKey}" != key) return null;
            keys.Add(read with { OnlyApproves = line.StartsWith(Approver, StringComparison.Ordinal) });
        }

        return keys.DistinctBy(k => k.Id).Count() == keys.Count && keys.GroupBy(k => k.Name).All(p => p.DistinctBy(k => k.OnlyApproves).Count() == 1) && keys.Exists(k => !k.OnlyApproves) ? keys : null;
    }
}

/// <param name="Number">See <see cref="PeopleList.Challenge"/>.</param>
public sealed record PeopleSignature(string Number, OwnerSignature Answer);

/// <summary>More than one owner may sign the same list: whoever adds a server signs it for that server, which knows only them at first.</summary>
public sealed record SignedPeople(PeopleList List, IReadOnlyList<PeopleSignature> Signatures);

/// <summary>Whose passkey counts on this server now.</summary>
/// <param name="Version">Of the signed list. 0: those from the command that joined the hub.</param>
public sealed record PeopleNow(int Version, IReadOnlyList<OwnerKey> Keys);
