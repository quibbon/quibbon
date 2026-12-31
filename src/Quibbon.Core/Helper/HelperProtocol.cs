using System.Security.Cryptography;
using System.Text.Json;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.History;
using Quibbon.Owners;
using Quibbon.Platform;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Helper;

/// <summary>The helper cannot be reached or could not do its work.</summary>
/// <param name="sent">The request had been sent, so nobody knows how far the helper got.</param>
public sealed class HelperException(string message, bool sent = false) : IOException(message)
{
    public bool Sent => sent;
}

public enum HelperOperation
{
    Check,
    Plan,
    Execute,
    Blocks,
    Unblock,

    /// <summary>The state of one monitored service or container.</summary>
    ServiceState,

    /// <summary>The attacks that the logs show now.</summary>
    Attacks,

    /// <summary>What the watches found. With the name <c>wait</c>, after all of them looked once.</summary>
    Watches,

    /// <summary>What Quibbon switched off and can switch on again.</summary>
    Changes,
    Undo,

    /// <summary>What was chosen on the dashboard to be watched.</summary>
    Watched,
    ChangeWatched,

    /// <summary>What runs here and could be watched.</summary>
    Look,

    /// <summary>Restore a backup for a test soon.</summary>
    TestBackup,

    /// <summary>What changed on the server lately.</summary>
    Timeline,

    /// <summary>Open the terminal. After the answer, the connection carries what it writes, and to the helper what is typed.</summary>
    Terminal,

    /// <summary>A number for something that an owner has to sign.</summary>
    AskOwner,

    /// <summary>Whether an owner signed it. The answer is the name.</summary>
    CheckOwner,

    /// <summary>Whose passkey counts here.</summary>
    People,

    /// <summary>A new list of them, which an owner signed. The answer is its number.</summary>
    ChangePeople,
}

/// <param name="Settings">The sender's <see cref="HelperProtocol.Fingerprint"/>.</param>
/// <param name="Name">The check, the action, the address to unblock, or the change to undo.</param>
public sealed record HelperRequest(HelperOperation Operation, string Settings, string Name = "")
{
    public Dictionary<string, string> Arguments { get; init; } = [];
    public List<string> Evidence { get; init; } = [];
    public string Preview { get; init; } = "";
    public string By { get; init; } = "";
    public WatchedChange? Change { get; init; }
    public TerminalInput? Size { get; init; }
    public Statement? Statement { get; init; }
    public OwnerSignature? Signature { get; init; }
    public SignedPeople? People { get; init; }
}

/// <param name="Refused">The request is not allowed.</param>
/// <param name="Failed">The request is allowed but something went wrong.</param>
public sealed record HelperResponse(string? Refused = null, string? Failed = null)
{
    public bool Succeeded { get; init; }

    /// <summary>The output of a check, the preview of an action, or what an action did.</summary>
    public string Text { get; init; } = "";
    public string Estimate { get; init; } = "";
    public List<Block> Blocks { get; init; } = [];
    public List<ServerChange> Changes { get; init; } = [];
    public List<Attack> Attacks { get; init; } = [];
    public WatchReport? Watches { get; init; }
    public WatchedAnswer? Watched { get; init; }
    public FoundHere? Found { get; init; }
    public List<ServerEvent> Events { get; init; } = [];
    public PeopleNow? People { get; init; }

    /// <summary>See <see cref="ActionResult.DoneAt"/>.</summary>
    public DateTimeOffset? DoneAt { get; init; }
}

/// <summary>One request and one response per connection, each as its length and then JSON.</summary>
public static class HelperProtocol
{
    public const string Wait = "wait";

    public static string DefaultEndpoint => OperatingSystem.IsWindows() ? "quibbon-helper" : "/run/quibbon/helper.sock";

    /// <summary>Both sides describe actions from their own copy of the settings. This tells whether the copies are the same, so that nobody
    /// sees "dry run" while the helper is live. What the dashboard chose is not in it, because the service takes that over from the helper.</summary>
    public static string Fingerprint(Settings settings) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { settings.Harness, settings.Terminal,
            Services = settings.Monitor.InFile?.Services ?? settings.Monitor.Services, settings.Diagnostics, settings.Attacks, Backups = settings.Monitor.InFile?.Backups ?? settings.Monitor.Backups, settings.Monitor.System, settings.Monitor.Security, settings.Monitor.Hardening, settings.Monitor.Containers, settings.Monitor.WebErrors, settings.Monitor.WebConfiguration, settings.Monitor.Changes, Kits = settings.KitPlaces,
            // The action that renews a certificate knows them by these.
            Websites = (settings.Monitor.InFile?.Websites ?? settings.Monitor.Websites).Select(w => new { w.Name, w.Url, w.Service }),
        })));

    public static Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellation) => Frames.WriteAsync(stream, message, null, cancellation);

    /// <exception cref="IOException">The other side hung up.</exception>
    /// <exception cref="JsonException">This is not a message.</exception>
    public static Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellation) => Frames.ReadAsync<T>(stream, null, Timeout.InfiniteTimeSpan, cancellation);
}
