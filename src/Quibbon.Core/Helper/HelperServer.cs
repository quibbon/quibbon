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

/// <summary>
/// The side with the rights. It offers the configured checks and actions and nothing else, and validates every request itself: the
/// service that sends them talks to the network and the LLM, so it is not trusted.
/// </summary>
public sealed class HelperServer(Settings settings, ProbeCatalog probes, Harness harness, BlockList blocks, IServiceManager services, IAttackReader attacks, IWatchSource watches, IChanges changes, IWatched watched, Action<Exception> unexpected, ITimeline? timeline = null, ITerminals? terminals = null, IOwners? owners = null)
{
    private const int MaxConnections = 16;
    private const string OtherSettings = "Quibbon and its helper started with different settings. Restart both, and keep harness, diagnostics and services in the settings file, not in environment variables.";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private readonly string _fingerprint = HelperProtocol.Fingerprint(settings);

    public async Task RunAsync(IHelperListener listener, CancellationToken cancellation)
    {
        using var free = new SemaphoreSlim(MaxConnections, MaxConnections);
        var running = new HashSet<Task>();
        try
        {
            while (true)
            {
                await free.WaitAsync(cancellation);
                var stream = await listener.AcceptAsync(cancellation);
                running.RemoveWhere(t => t.IsCompleted);
                running.Add(ServeAsync(stream, free, cancellation));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // An action that is stopped halfway still puts back what it changed.
            await Task.WhenAll(running);
        }
    }

    private async Task ServeAsync(Stream stream, SemaphoreSlim free, CancellationToken cancellation)
    {
        try
        {
            await using (stream)
            {
                HelperRequest request;
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    limit.CancelAfter(RequestTimeout);
                    request = await HelperProtocol.ReadAsync<HelperRequest>(stream, limit.Token);
                }

                if (request.Operation == HelperOperation.Terminal)
                {
                    await ServeTerminalAsync(stream, request, cancellation);
                    return;
                }

                // Not tied to the connection: an approved action runs to its end even when the service restarts.
                var response = await AnswerAsync(request, cancellation);
                await HelperProtocol.WriteAsync(stream, response, cancellation);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException)
        {
            // The other side hung up, sent nonsense or was too slow, or the helper is stopping. The audit log has what was done.
        }
        catch (Exception e)
        {
            unexpected(e);
        }
        finally
        {
            free.Release();
        }
    }

    private async Task ServeTerminalAsync(Stream stream, HelperRequest request, CancellationToken cancellation)
    {
        ITerminal terminal;
        try
        {
            if (request.Settings != _fingerprint) throw new IOException(OtherSettings);
            if (terminals is null) throw new RejectedException("There is no such operation.");
            terminal = await terminals.OpenAsync(request.Size ?? new TerminalInput(), request.By, cancellation);
        }
        catch (Exception e) when (e is RejectedException or IOException or ProcessFailedException)
        {
            await HelperProtocol.WriteAsync(stream, e is RejectedException ? new HelperResponse(Refused: e.Message) : new HelperResponse(Failed: e.Message), cancellation);
            return;
        }

        await using var _ = terminal;
        await HelperProtocol.WriteAsync(stream, new HelperResponse { Succeeded = true }, cancellation);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var typing = TypeAsync();
        var showing = ShowAsync();
        // Whichever side is done ends it for the other one.
        await Task.WhenAny(typing, showing);
        await end.CancelAsync();
        await Task.WhenAll(typing, showing);

        async Task TypeAsync()
        {
            while (true) await terminal.SendAsync(await HelperProtocol.ReadAsync<TerminalInput>(stream, end.Token), end.Token);
        }

        async Task ShowAsync()
        {
            var buffer = new byte[32 * 1024];
            while (await terminal.ReadAsync(buffer, end.Token) is > 0 and var count) await stream.WriteAsync(buffer.AsMemory(0, count), end.Token);
        }
    }

    internal async Task<HelperResponse> AnswerAsync(HelperRequest request, CancellationToken cancellation)
    {
        if (request.Settings != _fingerprint)
            return new HelperResponse(Failed: OtherSettings);
        var context = new ActionContext(request.Evidence);
        try
        {
            switch (request.Operation)
            {
                case HelperOperation.Check:
                    return new HelperResponse { Succeeded = true, Text = await probes.RunAsync(request.Name, request.Arguments, cancellation) };
                case HelperOperation.Plan:
                    var plan = await harness.PlanAsync(request.Name, request.Arguments, context, cancellation);
                    return new HelperResponse { Succeeded = true, Text = plan.Preview, Estimate = plan.Estimate };
                case HelperOperation.Execute:
                    var result = await harness.ExecuteAsync(request.Name, request.Arguments, request.Preview, context, request.By, cancellation);
                    return new HelperResponse { Succeeded = result.Succeeded, Text = result.Message, DoneAt = result.DoneAt };
                case HelperOperation.Blocks:
                    return new HelperResponse { Succeeded = true, Blocks = [.. blocks.Active] };
                case HelperOperation.Unblock:
                    return new HelperResponse { Succeeded = await blocks.UnblockAsync(request.Name, cancellation) };
                case HelperOperation.ServiceState:
                    if (!settings.Monitor.Services.Contains(request.Name)) return new HelperResponse(Refused: "This service is not in monitor.services.");
                    return new HelperResponse { Succeeded = true, Text = (await services.GetStateAsync(request.Name, cancellation)).ToString() };
                case HelperOperation.Attacks:
                    return new HelperResponse { Succeeded = true, Attacks = [.. await attacks.ReadAsync(cancellation)] };
                case HelperOperation.Watches:
                    return new HelperResponse { Succeeded = true, Watches = await watches.ReadAsync(request.Name == HelperProtocol.Wait, cancellation) };
                case HelperOperation.Changes:
                    return new HelperResponse { Succeeded = true, Changes = [.. (await changes.ListAsync(cancellation)).Select(c => c with { Data = [] })] };
                case HelperOperation.Undo:
                    return new HelperResponse { Succeeded = await changes.UndoAsync(request.Name, request.By, cancellation) };
                case HelperOperation.Watched:
                    return new HelperResponse { Succeeded = true, Watched = ForService(new WatchedAnswer(watched.Choices, [], [])) };
                case HelperOperation.ChangeWatched when request.Change is { } change:
                    return new HelperResponse { Succeeded = true, Watched = ForService(await watched.ChangeAsync(change, request.By, cancellation)) };
                case HelperOperation.Look:
                    return new HelperResponse { Succeeded = true, Found = await watched.LookAsync(cancellation) is var found ? found with { Kits = WithoutSecrets(found.Kits) } : null };
                case HelperOperation.TestBackup:
                    await watched.TestBackupAsync(request.Name, request.By, cancellation);
                    return new HelperResponse { Succeeded = true };
                case HelperOperation.Timeline when timeline is not null:
                    return new HelperResponse { Succeeded = true, Events = [.. await timeline.ReadAsync(fresh: false, cancellation)] };
                case HelperOperation.AskOwner when owners is not null:
                    return new HelperResponse { Succeeded = true, Text = await owners.AskAsync(cancellation) };
                case HelperOperation.CheckOwner when owners is not null && request is { Statement: { } statement, Signature: { } signature }:
                    return new HelperResponse { Succeeded = true, Text = await owners.CheckAsync(statement, signature, cancellation) };
                case HelperOperation.People when owners is not null:
                    return new HelperResponse { Succeeded = true, People = await owners.PeopleAsync(cancellation) };
                case HelperOperation.ChangePeople when owners is not null && request.People is { } people:
                    await owners.ChangePeopleAsync(people, cancellation);
                    return new HelperResponse { Succeeded = true, People = await owners.PeopleAsync(cancellation) };
                default:
                    return new HelperResponse(Refused: "There is no such operation.");
            }
        }
        catch (RejectedException e)
        {
            return new HelperResponse(Refused: e.Message);
        }
        catch (Exception e) when (e is ActionFailedException or ProcessFailedException)
        {
            return new HelperResponse(Failed: e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            unexpected(e);
            return new HelperResponse(Failed: "The helper had an unexpected error. Its log has the details.");
        }
    }

    private static WatchedAnswer ForService(WatchedAnswer answer) => answer with { Choices = answer.Choices with { Kits = WithoutSecrets(answer.Choices.Kits) } };

    /// <summary>The environment of an application may contain a password, and only the helper needs it.</summary>
    private static List<KitUse> WithoutSecrets(IReadOnlyList<KitUse> kits) => kits.Select(k => new KitUse { Kit = k.Kit, Name = k.Name, In = k.In, RunAs = k.RunAs, Options = k.Options, Limits = k.Limits, Off = k.Off }).ToList();
}
