using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Accounts;

/// <summary>Something that happened with a client.</summary>
/// <param name="By">Who did it: somebody of the client, or of the team.</param>
/// <param name="What">What this person did, such as <c>signed in</c>.</param>
public sealed record ClientEntry(DateTimeOffset At, string By, string What)
{
    /// <summary>It was somebody of the team, whose name the people of the client do not see.</summary>
    public bool IsTeam { get; init; }

    /// <summary>The server that it is about, or empty.</summary>
    public string Server { get; init; } = "";

    /// <summary>What only the team reads, such as an address on the network.</summary>
    public string Detail { get; init; } = "";

    /// <summary>The people of the client do not see this entry at all.</summary>
    public bool IsForTeam { get; init; }
}

/// <param name="Older">Where the entries before these begin, or null when there are none.</param>
public sealed record ClientEntries(IReadOnlyList<ClientEntry> Entries, long? Older);

/// <summary>
/// What happened with each client, in a file of its own. An entry is written for the client that a server or a person belongs to at that moment, so a client never
/// finds anything from before a server was theirs, or from after. The audit log has everything too, and stays the one to trust when they differ.
/// </summary>
public sealed class ClientLog(string folder, Hub hub, TimeProvider clock, ILogger<ClientLog> logger)
{
    private const int OnePage = 50, Block = 64 * 1024, MostBlocks = 16;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>What only looks, or only asks the AI, is no entry. A test wants each operation here or in <see cref="WordsFor"/>.</summary>
    internal static readonly IReadOnlySet<ServerOperation> OnlyLooks = new HashSet<ServerOperation>
    {
        ServerOperation.Summary, ServerOperation.State, ServerOperation.Incident, ServerOperation.Incidents, ServerOperation.Check, ServerOperation.Ask, ServerOperation.Say, ServerOperation.Plan, ServerOperation.NextQuestion, ServerOperation.Answer,
        ServerOperation.LookAround, ServerOperation.ShowJob, ServerOperation.SearchMemory, ServerOperation.ExportMemory, ServerOperation.Timeline, ServerOperation.Trends, ServerOperation.Week, ServerOperation.AttackDay,
        // The hub passes on what an owner signed. That is in the log since the signature.
        ServerOperation.People,
    };

    private readonly Lock _lock = new();

    public static string FolderIn(string data) => Path.Combine(data, "client-log");

    /// <param name="client">The id of the client. Empty, for the team: nothing is written.</param>
    public void Write(string client, ClientEntry entry)
    {
        if (client.Length == 0) return;
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(folder);
                var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.Read };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var file = new FileStream(FileOf(client), options);
                // After a crash, the last line can be a part of one.
                var isWhole = file.Length == 0 || file.Seek(-1, SeekOrigin.End) >= 0 && file.ReadByte() == '\n';
                file.Seek(0, SeekOrigin.End);
                file.Write(Encoding.UTF8.GetBytes($"{(isWhole ? "" : "\n")}{JsonSerializer.Serialize(entry, JsonSerializerOptions.Web)}\n"));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // What was done is done, and the audit log has it.
            logger.LogWarning(e, "The log of a client cannot be written");
        }
    }

    /// <summary>For something that a person did just now.</summary>
    public void Write(string client, string by, string what, bool isTeam, string server = "", string detail = "", bool isForTeam = false) =>
        Write(client, new ClientEntry(clock.GetUtcNow(), by, Text.OneLine(what, 600)) { IsTeam = isTeam, Server = server, Detail = Text.OneLine(detail, 300), IsForTeam = isForTeam });

    /// <summary>The newest entries first. Only the end of the file is read, however long it is.</summary>
    /// <param name="client">The id of a client that exists.</param>
    /// <param name="before">What <see cref="ClientEntries.Older"/> said, or null for the newest.</param>
    /// <param name="forTeam">With everything. Otherwise only what the people of the client may see.</param>
    public ClientEntries Read(string client, long? before, bool forTeam)
    {
        var found = new List<ClientEntry>();
        lock (_lock)
        {
            if (!File.Exists(FileOf(client))) return new ClientEntries(found, null);
            using var file = new FileStream(FileOf(client), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var end = Math.Clamp(before ?? file.Length, 0, file.Length);
            var bytes = new byte[Block];
            for (var i = 0; i < MostBlocks && end > 0 && found.Count < OnePage; i++)
            {
                var start = Math.Max(0, end - Block);
                var block = bytes.AsSpan(0, (int)(end - start));
                file.Position = start;
                file.ReadExactly(block);
                // The first line of a block began in the one before, which reads it whole.
                var first = start == 0 ? 0 : block[..^1].IndexOf((byte)'\n') + 1;
                var last = block.Length;
                while (last > first && found.Count < OnePage)
                {
                    var from = first + block[first..(last - 1)].LastIndexOf((byte)'\n') + 1;
                    if (Parse(block[from..last]) is { } entry && (forTeam || !entry.IsForTeam)) found.Add(forTeam ? entry : ForClient(entry));
                    last = from;
                }

                end = start + (last > 0 ? last : 0);
                // No line is this long. Whatever it is, it must not stop the reading.
                if (last == block.Length) end = start;
            }

            return new ClientEntries(found, end > 0 ? end : null);
        }
    }

    /// <summary>Without what is only for the team.</summary>
    private static ClientEntry ForClient(ClientEntry entry) => new(entry.At, entry.IsTeam ? "" : entry.By, entry.What) { IsTeam = entry.IsTeam, Server = entry.Server };

    private static ClientEntry? Parse(ReadOnlySpan<byte> line)
    {
        try
        {
            return JsonSerializer.Deserialize<ClientEntry>(line, JsonSerializerOptions.Web) is { By: not null, What: not null } entry ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>With the client itself.</summary>
    public void Forget(string client)
    {
        lock (_lock)
            if (File.Exists(FileOf(client))) File.Delete(FileOf(client));
    }

    private string FileOf(string client) => Path.Combine(folder, $"{client}.jsonl");

    /// <summary>For <see cref="Hub.Calling"/>: every order that the hub gives to a server of a client, whoever gave it and wherever.</summary>
    /// <returns>What to do with the answer, or null when there is nothing to write.</returns>
    public Func<ServerResponse, Task>? Calling(string server, ServerRequest request)
    {
        // Whose server it was when somebody decided, and not after the action.
        if (hub.ClientOf(server) is not { Length: > 0 } client || WordsFor(request) is not { } words) return null;
        var label = hub.LabelOf(server);
        return async response =>
        {
            if (!response.IsOk && response.Status != ServerResponse.Lost) return;
            if (request.Operation is ServerOperation.Approve or ServerOperation.Decline) words += await DescribeAsync(label, client, request);
            if (request.Operation == ServerOperation.Approve && response.IsOk) words = $"{words.TrimEnd('.')}. {(HasWorked(response) ? "It worked." : "It did not work.")}";
            Write(client, AccountPages.Who(request.By), response.IsOk ? words : $"{words} (the server did not answer, so it may not have happened)", isTeam: !request.IsOfClient, label);
        };
    }

    private readonly ConcurrentDictionary<(string Client, string By, string Server), DateOnly> _looked = [];

    /// <summary>On a hub for customers, they see when somebody of the team looked into a server. Once a day for each person and server, because an open page asks all the time.</summary>
    public void TeamLooks(string server, ClaimsPrincipal user)
    {
        if (Reach.IsClient(user) || !hub.IsTheirs(server) || hub.ClientOf(server) is not { Length: > 0 } client) return;
        var (by, today) = (AccountPages.Who(user.Identity!.Name!), DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime));
        if (_looked.TryGetValue((client, by, server), out var last) && last == today) return;
        _looked[(client, by, server)] = today;
        Write(client, by, "looked into this server", isTeam: true, hub.LabelOf(server));
    }

    private static bool HasWorked(ServerResponse response)
    {
        try
        {
            return response.Read<ActionResult>().Succeeded;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>What was approved or declined. The order has only its number.</summary>
    private async Task<string> DescribeAsync(string server, string client, ServerRequest request)
    {
        try
        {
            using var limit = new CancellationTokenSource(Patience);
            if (hub.FindOf(client, server) is not { } member) return "";
            var response = await member.Server.CallAsync(new ServerRequest(ServerOperation.Incident, request.Name), limit.Token);
            return response.Status == StatusCodes.Status200OK && response.Read<Incident>().Proposals.FirstOrDefault(p => p.Id == request.Proposal) is { } proposal ? $": {Text.OneLine(proposal.Preview, 400)}" : "";
        }
        catch (Exception e) when (e is OperationCanceledException or JsonException)
        {
            return "";
        }
    }

    /// <summary>Without what the team wrote itself, such as a note for the AI.</summary>
    /// <returns>Null when it changes nothing.</returns>
    internal static string? WordsFor(ServerRequest request)
    {
        var name = Text.OneLine(request.Name, 100);
        return request.Operation switch
        {
            ServerOperation.Approve => "approved an action",
            ServerOperation.Decline => "declined an action",
            ServerOperation.Execute => $"approved the action {name}: {Text.OneLine(request.Text, 400)}",
            ServerOperation.RunAutomation => $"started the task {name}",
            ServerOperation.SaveAutomation => name.Length > 0 ? $"changed the task {name}" : "added a task",
            ServerOperation.DeleteAutomation => $"deleted the task {name}",
            ServerOperation.PauseAutomation => $"paused or resumed the task {name}",
            ServerOperation.Unblock => $"unblocked the address {name}",
            ServerOperation.BlockAttacker => "blocked an attacker",
            ServerOperation.BlockRange => "blocked the range of an attacker",
            ServerOperation.SwitchAutoBlock => $"switched the blocking of clear attackers {Of(request.Text)}",
            ServerOperation.SwitchRulesFirst => $"switched the explaining of known attacks without the AI {Of(request.Text)}",
            ServerOperation.SwitchWebsiteRules => $"switched the rules for websites that are down {Of(request.Text)}",
            ServerOperation.ChooseMode => $"changed what Quibbon may do itself: {name}",
            ServerOperation.Undo => "undid a change",
            ServerOperation.SwitchAlerts => $"switched messages {Of(request.Text)}",
            ServerOperation.ChangeWatched => "changed what is watched",
            ServerOperation.LeaveNew => "left something new unwatched",
            ServerOperation.SaveJob => "added or changed a job that reports",
            ServerOperation.RemoveJob => "removed a job that reports",
            ServerOperation.AddNote => "wrote a note for the AI",
            ServerOperation.Forget => "deleted a note for the AI",
            ServerOperation.CleanMemory => request.Name == "trial" ? null : "cleaned up what Quibbon remembers",
            ServerOperation.ImportMemory => "imported what Quibbon remembers",
            ServerOperation.SwitchMemory => $"switched the memory of the AI {Of(request.Text)}",
            ServerOperation.TestBackup => "asked for a test of a backup",
            ServerOperation.TestHardening => "started the hardening test",
            ServerOperation.Ignore => "closed problems without a fix",
            ServerOperation.Hide => "took problems off the list",
            _ => null,
        };

        static string Of(string text) => text == "on" ? "on" : "off";
    }
}
