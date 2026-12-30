using System.Text.Json;
using Quibbon.Actions;
using Quibbon.Attacks;
using Quibbon.History;
using Quibbon.Owners;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Security;
using Quibbon.Watches;

namespace Quibbon.Helper;

/// <summary>The side without rights: asks the helper for everything that needs some.</summary>
public sealed class HelperClient(Settings settings, string endpoint)
{
    private readonly string _fingerprint = HelperProtocol.Fingerprint(settings);

    /// <exception cref="RejectedException">The helper does not allow it.</exception>
    /// <exception cref="HelperException">The helper cannot be reached, or it failed.</exception>
    public async Task<HelperResponse> SendAsync(HelperRequest request, CancellationToken cancellation)
    {
        HelperResponse response;
        var sent = false;
        try
        {
            await using var stream = await HelperTransport.ConnectAsync(endpoint, cancellation);
            sent = true;
            await HelperProtocol.WriteAsync(stream, request with { Settings = _fingerprint }, cancellation);
            response = await HelperProtocol.ReadAsync<HelperResponse>(stream, cancellation);
        }
        catch (Exception e) when (e is IOException or JsonException or TimeoutException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            throw new HelperException(sent ? "The connection to the Quibbon helper broke." : $"The Quibbon helper cannot be reached: {e.Message}", sent);
        }

        return Checked(response);
    }

    /// <summary>Sends a request whose connection goes on after the answer.</summary>
    /// <exception cref="RejectedException">The helper does not allow it.</exception>
    /// <exception cref="HelperException">The helper cannot be reached, or it failed.</exception>
    public async Task<Stream> OpenAsync(HelperRequest request, CancellationToken cancellation)
    {
        Stream? stream = null;
        try
        {
            stream = await HelperTransport.ConnectAsync(endpoint, cancellation);
            await HelperProtocol.WriteAsync(stream, request with { Settings = _fingerprint }, cancellation);
            Checked(await HelperProtocol.ReadAsync<HelperResponse>(stream, cancellation));
            return stream;
        }
        catch (Exception e)
        {
            if (stream is not null) await stream.DisposeAsync();
            if (e is HelperException || e is not (IOException or JsonException or TimeoutException or UnauthorizedAccessException or System.Net.Sockets.SocketException)) throw;
            throw new HelperException($"The Quibbon helper cannot be reached: {e.Message}");
        }
    }

    private static HelperResponse Checked(HelperResponse response)
    {
        if (response.Refused is { } refused) throw new RejectedException(refused);
        return response.Failed is { } failed ? throw new HelperException(failed) : response;
    }
}

/// <summary>A check that the helper runs.</summary>
public sealed class RemoteProbe(IProbe probe, HelperClient helper) : IProbe
{
    public string Name => probe.Name;
    public string Description => probe.Description;
    public IReadOnlyList<Parameter> Parameters => probe.Parameters;
    public bool IsOffered => probe.IsOffered;

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.Check, "", Name) { Arguments = arguments.ToDictionary() }, cancellation)).Text;
}

/// <summary>The harness as the service sees it: it knows the actions from the settings, but only the helper can carry them out.</summary>
/// <param name="known">Describes the actions. It is never asked to run one.</param>
public sealed class RemoteHarness(Harness known, HelperClient helper) : IHarness
{
    public bool DryRun => known.DryRun;
    public IReadOnlyList<IServerAction> Available => known.Available;
    public ActionMode Mode(string action) => known.Mode(action);
    public IReadOnlyList<ActionChoice> Choices => known.Choices;
    public void Choose(string action, ActionMode mode, string by) => known.Choose(action, mode, by);
    public bool TryTakeAutomaticRun(string action, IReadOnlyDictionary<string, string> arguments) => known.TryTakeAutomaticRun(action, arguments);

    public async Task<ActionPreview> PlanAsync(string name, IReadOnlyDictionary<string, string> arguments, ActionContext context, CancellationToken cancellation)
    {
        RequireOn(name);
        try
        {
            var response = await helper.SendAsync(new HelperRequest(HelperOperation.Plan, "", name) { Arguments = new(arguments), Evidence = [.. context.Evidence] }, cancellation);
            return new ActionPreview(response.Text) { Estimate = response.Estimate };
        }
        catch (HelperException e)
        {
            throw new RejectedException($"The action cannot be prepared: {e.Message}");
        }
    }

    public async Task<ActionResult> ExecuteAsync(string name, IReadOnlyDictionary<string, string> arguments, string approvedPreview, ActionContext context, string approvedBy, CancellationToken cancellation)
    {
        try
        {
            RequireOn(name);
            var response = await helper.SendAsync(new HelperRequest(HelperOperation.Execute, "", name)
            {
                Arguments = new(arguments), Evidence = [.. context.Evidence], Preview = approvedPreview, By = approvedBy,
            }, cancellation);
            return new ActionResult(response.Succeeded, response.Text) { DoneAt = response.DoneAt };
        }
        catch (RejectedException e)
        {
            return new ActionResult(false, $"Not run: {e.Message}");
        }
        catch (HelperException e)
        {
            return new ActionResult(false, e.Sent ? $"{e.Message} The action may have run. Check the server's state." : $"Not run: {e.Message}");
        }
        finally
        {
            known.HasActed();
        }
    }

    /// <summary>The helper only knows the settings file, not what was switched off on the dashboard.</summary>
    private void RequireOn(string action)
    {
        if (Mode(action) == ActionMode.Off) throw new RejectedException($"The action '{Text.OneLine(action, 60)}' is switched off.");
    }
}

public sealed class RemoteBlocks(HelperClient helper) : IBlocks
{
    public async Task<IReadOnlyList<Block>> ListAsync(CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.Blocks, ""), cancellation)).Blocks;

    public async Task<bool> UnblockAsync(string address, CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.Unblock, "", address), cancellation)).Succeeded;
}

public sealed class RemoteChanges(HelperClient helper) : IChanges
{
    public async Task<IReadOnlyList<ServerChange>> ListAsync(CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.Changes, ""), cancellation)).Changes;

    public async Task<bool> UndoAsync(string id, string by, CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.Undo, "", id) { By = by }, cancellation)).Succeeded;
}

/// <summary>The helper knows the owners and checks what they signed.</summary>
public sealed class RemoteOwners(HelperClient helper) : IOwners
{
    public async Task<string> AskAsync(CancellationToken cancellation) => (await helper.SendAsync(new HelperRequest(HelperOperation.AskOwner, ""), cancellation)).Text;

    public async Task<string> CheckAsync(Statement statement, OwnerSignature signature, CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.CheckOwner, "") { Statement = statement, Signature = signature }, cancellation)).Text;

    public async Task<PeopleNow> PeopleAsync(CancellationToken cancellation) => Of(await helper.SendAsync(new HelperRequest(HelperOperation.People, ""), cancellation));

    public async Task<int> ChangePeopleAsync(SignedPeople people, CancellationToken cancellation) =>
        Of(await helper.SendAsync(new HelperRequest(HelperOperation.ChangePeople, "") { People = people }, cancellation)).Version;

    private static PeopleNow Of(HelperResponse response) => response.People ?? throw new HelperException("The helper did not say who may sign.");
}

/// <summary>The helper decides whether there is a terminal, and for whom.</summary>
public sealed class RemoteTerminals(HelperClient helper) : ITerminals
{
    public async Task<ITerminal> OpenAsync(TerminalInput size, string by, CancellationToken cancellation) =>
        new Remote(await helper.OpenAsync(new HelperRequest(HelperOperation.Terminal, "") { Size = size, By = by }, cancellation));

    private sealed class Remote(Stream stream) : ITerminal
    {
        private readonly SemaphoreSlim _writing = new(1, 1);

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation) => stream.ReadAsync(buffer, cancellation);

        public async Task SendAsync(TerminalInput input, CancellationToken cancellation)
        {
            await _writing.WaitAsync(cancellation);
            try
            {
                // Half a message would confuse everything after it, so a page that goes away does not stop it.
                await HelperProtocol.WriteAsync(stream, input, CancellationToken.None);
            }
            finally
            {
                _writing.Release();
            }
        }

        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}

/// <summary>The helper looks by itself, and again before the check for the AI.</summary>
public sealed class RemoteTimeline(HelperClient helper) : ITimeline
{
    public async Task<IReadOnlyList<ServerEvent>> ReadAsync(bool fresh, CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.Timeline, ""), cancellation)).Events;
}

public sealed class RemoteAttacks(HelperClient helper) : IAttackReader
{
    public async Task<IReadOnlyList<Attack>> ReadAsync(CancellationToken cancellation)
    {
        try
        {
            return (await helper.SendAsync(new HelperRequest(HelperOperation.Attacks, ""), cancellation)).Attacks;
        }
        catch (Exception e) when (e is HelperException or RejectedException)
        {
            throw new ProcessFailedException(e.Message);
        }
    }
}

/// <summary>Containers as the service sees them: it has no access to Docker, because that would give it full rights.</summary>
public sealed class RemoteContainers(HelperClient helper) : IServiceManager
{
    public async Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation)
    {
        try
        {
            return Enum.TryParse<ServiceState>((await helper.SendAsync(new HelperRequest(HelperOperation.ServiceState, "", service), cancellation)).Text, out var state) ? state : ServiceState.Unknown;
        }
        catch (Exception e) when (e is HelperException or RejectedException)
        {
            throw new ProcessFailedException(e.Message);
        }
    }

    public Task<string> DescribeAsync(string service, CancellationToken cancellation) => throw new NotSupportedException("The helper runs this check.");

    public Task RestartAsync(string service, CancellationToken cancellation) => throw new NotSupportedException("The helper runs this action.");

    public Task StopAsync(string service, CancellationToken cancellation) => throw new NotSupportedException("The helper runs this action.");
}

/// <summary>The helper keeps what was chosen. The service has a copy, so that it watches the same when the helper does not answer at the start.</summary>
public sealed class RemoteWatched(HelperClient helper, WatchedList copy) : IWatched
{
    public WatchedChoices Choices => copy.Choices;

    public async Task SyncAsync(CancellationToken cancellation)
    {
        try
        {
            Take(await helper.SendAsync(new HelperRequest(HelperOperation.Watched, ""), cancellation));
        }
        catch (Exception e) when (e is HelperException or RejectedException)
        {
            // The dashboard says that the helper is away. Until then, the copy counts.
        }
    }

    public async Task<WatchedAnswer> ChangeAsync(WatchedChange change, string by, CancellationToken cancellation) =>
        Take(await helper.SendAsync(new HelperRequest(HelperOperation.ChangeWatched, "") { Change = change, By = by }, cancellation));

    public async Task<FoundHere> LookAsync(CancellationToken cancellation) =>
        (await helper.SendAsync(new HelperRequest(HelperOperation.Look, ""), cancellation)).Found ?? throw new HelperException("The helper gave no answer.");

    public Task TestBackupAsync(string backup, string by, CancellationToken cancellation) => helper.SendAsync(new HelperRequest(HelperOperation.TestBackup, "", backup) { By = by }, cancellation);

    private WatchedAnswer Take(HelperResponse response)
    {
        var answer = response.Watched ?? throw new HelperException("The helper gave no answer.");
        copy.Set(answer.Choices);
        return answer;
    }
}

/// <summary>What the helper watches.</summary>
public sealed class RemoteWatches(HelperClient helper) : IWatchSource
{
    public async Task<WatchReport> ReadAsync(bool wait, CancellationToken cancellation)
    {
        try
        {
            return (await helper.SendAsync(new HelperRequest(HelperOperation.Watches, "", wait ? HelperProtocol.Wait : ""), cancellation)).Watches ?? throw new ProcessFailedException("The helper gave no answer.");
        }
        catch (Exception e) when (e is HelperException or RejectedException)
        {
            throw new ProcessFailedException(e.Message);
        }
    }
}
