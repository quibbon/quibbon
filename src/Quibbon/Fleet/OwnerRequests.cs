using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.Incidents;

namespace Quibbon.Fleet;

/// <summary>What a server with <c>fleet.access</c> <c>owner</c> asks for before it does what its hub passes on.</summary>
public enum Need
{
    /// <summary>It is never done for a hub.</summary>
    Refused,

    /// <summary>It only shows something.</summary>
    Nothing,

    /// <summary>It changes nothing on the server that matters: a question for the AI, a note, or taking something off a list that is over.</summary>
    Harmless,

    /// <summary>One of the owners has to sign it.</summary>
    Owner,
}

/// <summary>What an owner has to sign, for the approval page.</summary>
/// <param name="Keys">The ids of the passkeys that this server trusts, so that the browser offers the right one.</param>
public sealed record ToSign(string Server, string Machine, string Number, string Subject, string Choice, string Text, IReadOnlyList<string> Keys);

/// <summary>Sorts everything a hub can ask for. What is not in here is refused, so a new operation has to be thought about first.</summary>
public static class OwnerRequests
{
    public static Need Of(ServerRequest request) => request.Operation switch
    {
        ServerOperation.Summary or ServerOperation.State or ServerOperation.Incident or ServerOperation.Incidents or ServerOperation.Check or ServerOperation.SearchMemory or ServerOperation.ExportMemory
            or ServerOperation.Timeline or ServerOperation.Trends or ServerOperation.Week or ServerOperation.AttackDay or ServerOperation.LookAround or ServerOperation.Plan
            or ServerOperation.NextQuestion or ServerOperation.Answer
            // A new list has its own signature in it.
            or ServerOperation.People => Need.Nothing,
        ServerOperation.CleanMemory when request.Name == LocalServer.Trial => Need.Nothing,
        ServerOperation.Ask or ServerOperation.Say or ServerOperation.AddNote or ServerOperation.RunAutomation or ServerOperation.Hide or ServerOperation.TestHardening => Need.Harmless,
        // Also only trying a change: the server visits the addresses in it, which a hub could use to look around in the network of the server.
        ServerOperation.ChangeWatched => Need.Owner,
        ServerOperation.Approve or ServerOperation.Decline or ServerOperation.Execute or ServerOperation.BlockAttacker or ServerOperation.BlockRange or ServerOperation.Unblock or ServerOperation.Undo
            or ServerOperation.SaveAutomation or ServerOperation.DeleteAutomation or ServerOperation.PauseAutomation or ServerOperation.SwitchAlerts or ServerOperation.SwitchAutoBlock or ServerOperation.SwitchRulesFirst or ServerOperation.SwitchWebsiteRules or ServerOperation.ChooseMode
            or ServerOperation.LeaveNew or ServerOperation.SaveJob or ServerOperation.ShowJob or ServerOperation.RemoveJob or ServerOperation.Forget or ServerOperation.CleanMemory or ServerOperation.SwitchMemory
            or ServerOperation.TestBackup or ServerOperation.Ignore => Need.Owner,
        // Nobody can read a whole file before signing it.
        ServerOperation.ImportMemory => Need.Refused,
        _ => Need.Refused,
    };

    /// <summary>Ties the signature to every part of the request, also to those that the text shows in other words.</summary>
    public static string SubjectOf(ServerRequest request) => $"{request.Operation}:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        request.Operation, request.Name, request.Proposal, request.Text, request.Evidence, request.Failed,
        Arguments = request.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => new[] { a.Key, a.Value }),
    })));

    private static readonly JsonSerializerOptions Readable = new(IncidentStore.Json) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Everything that is in it, one value per line. It goes through all properties, so one that is added later cannot be forgotten here.</summary>
    internal static string Lines<T>(T value, params string[] without)
    {
        var lines = new List<string>();
        var all = JsonSerializer.SerializeToNode(value, IncidentStore.Json)!.AsObject();
        foreach (var name in without) all.Remove(name);
        Add(all, "");
        return string.Join('\n', lines);

        void Add(JsonObject node, string before)
        {
            foreach (var (name, item) in node)
            {
                if (item is null or JsonArray { Count: 0 }) continue;
                if (item is JsonObject inner) Add(inner, $"{before}{name}, ");
                else if (item is not JsonArray list) Line($"{before}{name}", item);
                else
                    for (var i = 0; i < list.Count; i++)
                        if (list[i] is JsonObject one) Add(one, $"{before}{name} {i + 1}, ");
                        else Line($"{before}{name}", list[i]);
            }
        }

        // A line break in a value must not look like the next line.
        void Line(string name, JsonNode? item)
        {
            if (item is JsonValue text && text.TryGetValue<string>(out var plain))
            {
                if (plain.Length > 0) lines.Add($"{name}: {One(plain)}");
            }
            else
            {
                lines.Add($"{name}: {item?.ToJsonString() ?? "null"}");
            }
        }
    }

    /// <summary>The action and every value it gets, whatever its own description says about them.</summary>
    internal static string Call(string action, IReadOnlyDictionary<string, string> arguments) =>
        string.Join('\n', arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{One(a.Key)}: {One(a.Value)}").Prepend($"Action: {One(action)}"));

    internal static string One(string text) => text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029') ? JsonSerializer.Serialize(text, Readable) : text;
}

public sealed partial class LocalServer
{
    /// <summary>Says in full what the request would do here, from what this server knows and not from what the hub says about it.</summary>
    /// <returns>Null when there is nothing with this name.</returns>
    /// <exception cref="RejectedException">It cannot be done.</exception>
    internal async Task<string?> DescribeAsync(ServerRequest request, CancellationToken cancellation)
    {
        var (name, isOn) = (OwnerRequests.One(request.Name), request.Text == On);
        switch (request.Operation)
        {
            case ServerOperation.Approve or ServerOperation.Decline:
                return store.Find(request.Name)?.Proposals.FirstOrDefault(p => p.Id == request.Proposal && p.State == ProposalState.Pending) is { } proposal ? $"{proposal.Preview}\n\n{OwnerRequests.Call(proposal.Action, proposal.Arguments)}" : null;
            case ServerOperation.Execute:
                var plan = await harness.PlanAsync(request.Name, request.Arguments, new ActionContext(request.Evidence), cancellation);
                return plan.Preview == request.Text ? $"{plan.Preview}\n\n{OwnerRequests.Call(request.Name, request.Arguments)}" : throw new RejectedException("The server would now do something else. Ask it again.");
            case ServerOperation.BlockAttacker:
                return Attack.AddressOf(store.Find(request.Name)?.RuleKey) is { } address ? $"Block the address {address} in the firewall of this server." : null;
            case ServerOperation.BlockRange:
                return Attack.RangeOf(store.Find(request.Name)?.RuleKey) is { } range ? $"Block the whole range {range} in the firewall of this server." : null;
            case ServerOperation.Unblock:
                return (await blocks.ListAsync(cancellation)).Any(b => b.Address == request.Name) ? $"No longer block {name}." : null;
            case ServerOperation.Undo:
                return changes is not null && (await changes.ListAsync(cancellation)).FirstOrDefault(c => c.Id == request.Name) is { } change ? $"Take this back: {change.Title}" : null;
            case ServerOperation.SaveAutomation:
                return $"{(request.Name.Length > 0 ? $"Change the automation {name}." : "Add an automation.")}\n\n{OwnerRequests.Lines(ReadAutomation(request.Text))}";
            case ServerOperation.DeleteAutomation:
                return schedule.Find(request.Name) is null ? null : $"Delete the automation {name}.";
            case ServerOperation.PauseAutomation:
                RequireSwitch(request);
                return schedule.Find(request.Name) is null ? null : $"{(isOn ? "Pause" : "Go on with")} the automation {name}.";
            case ServerOperation.SwitchAlerts:
                RequireSwitch(request);
                return NameOfAlerts(request.Name) is { } alerts ? $"Switch messages about this {request.Text}: {alerts}" : null;
            case ServerOperation.SwitchAutoBlock:
                RequireSwitch(request);
                return isOn ? "Block clear attackers for 24 hours without asking." : "No longer block clear attackers without asking.";
            case ServerOperation.SwitchRulesFirst:
                RequireSwitch(request);
                return isOn ? "Explain known attacks by rules, without the AI." : "Let the AI look at every attack.";
            case ServerOperation.SwitchWebsiteRules:
                RequireSwitch(request);
                return isOn ? "Let rules look first at websites that are down." : "Let the AI look at once at every website that is down.";
            case ServerOperation.ChooseMode:
                var mode = request.Text switch { "ask" => "asks first, each time", "auto" => "runs WITHOUT asking", "off" => "is switched off", _ => throw new RejectedException("There is no such mode.") };
                return harness.Choices.FirstOrDefault(c => c.Name == request.Name) is { } choice ? $"From now on, the action {name} {mode}.\n\nWhat it does: {choice.Description}" : null;
            case ServerOperation.ChangeWatched:
                return $"{(ReadChange(request.Text) is { IsTrial: true } ? "Only try this change of what is watched:" : "Change what is watched:")}\n\n{OwnerRequests.Lines(ReadChange(request.Text), "isComplete", "isTrial")}";
            case ServerOperation.LeaveNew:
                return news?.Open.FirstOrDefault(n => n.Key == request.Name) is null ? null : $"Do not watch this, and do not mention it again: {name}";
            case ServerOperation.SaveJob:
                return $"{(ReadJob(request.Text).Id.Length > 0 ? "Change a job that has to report." : "Add a job that has to report.")}\n\n{OwnerRequests.Lines(ReadJob(request.Text))}";
            case ServerOperation.ShowJob:
                return JobName(request.Name) is { } shown ? $"Show the hub the command with which the job {shown} reports. It contains the key of the job." : null;
            case ServerOperation.RemoveJob:
                return JobName(request.Name) is { } removed ? $"The job {removed} no longer has to report." : null;
            case ServerOperation.Forget:
                return memory?.Store.Content is not { } content ? null
                    : content.Notes.FirstOrDefault(n => n.Id == request.Name) is { } note ? $"Delete this note for the AI: {note.Text}"
                    : content.Lessons.FirstOrDefault(l => l.Key == request.Name) is { } lesson ? $"Forget what helped against this problem: {lesson.Title}" : null;
            case ServerOperation.CleanMemory:
                if (memory is null) return null;
                var gone = memory.Store.Search(ReadFilter(request.Text));
                return $"Delete {gone.Notes.Count} notes and what helped against {gone.Lessons.Count} problems from the memory of the AI.\n\n{OwnerRequests.Lines(ReadFilter(request.Text))}".TrimEnd();
            case ServerOperation.SwitchMemory:
                RequireSwitch(request);
                return $"The AI {(isOn ? "uses" : "does not use")} its memory.";
            case ServerOperation.TestBackup:
                return $"Restore the backup {name} for a test soon.";
            case ServerOperation.Ignore:
                var titles = ReadIds(request.Text).Select(id => store.Find(id)).OfType<Incident>().Select(i => $"- {OwnerRequests.One(i.Title)}").ToList();
                return titles.Count == 0 ? null : $"Close these problems without a fix:\n\n{string.Join('\n', titles)}";
            default:
                return null;
        }

        string? JobName(string id) => jobs?.All.FirstOrDefault(j => j.Id == id)?.Name;

        static void RequireSwitch(ServerRequest request)
        {
            if (request.Text is not (On or Off)) throw new RejectedException("It can only be switched on or off.");
        }
    }

    private static List<string> ReadIds(string json)
    {
        try
        {
            return [.. (JsonSerializer.Deserialize<List<string?>>(json) ?? []).OfType<string>()];
        }
        catch (JsonException)
        {
            throw new RejectedException("The list cannot be read.");
        }
    }

    private string? NameOfAlerts(string name) => AlertSwitches.Topics.FirstOrDefault(t => t.Id == name)?.Title ?? (name == AlertSwitches.AtOnce ? AlertSwitches.AtOnceTitle : null)
        ?? _switches.Problems.GetValueOrDefault(name) ?? (store.Find(name) is { RuleKey: not null } incident ? incident.Title : null);
}
