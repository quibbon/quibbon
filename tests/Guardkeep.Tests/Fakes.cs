using Guardkeep.Actions;
using Guardkeep.Attacks;
using Guardkeep.Incidents;
using Guardkeep.Llm;
using Guardkeep.Platform;
using Guardkeep.Probes;

namespace Guardkeep.Tests;

internal sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);

    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => Now;

    public override TimeZoneInfo LocalTimeZone => Zone;
}

internal sealed class FakeRunner(Func<string, IReadOnlyList<string>, ProcessResult>? answer = null) : IProcessRunner
{
    public List<(string File, IReadOnlyList<string> Arguments, string? Input)> Calls { get; } = [];
    public List<IReadOnlyDictionary<string, string>?> Environments { get; } = [];

    public Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellation, string? input = null, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        Calls.Add((file, arguments, input));
        Environments.Add(environment);
        return Task.FromResult(answer?.Invoke(file, arguments) ?? new ProcessResult(0, "", ""));
    }
}

internal sealed class FakeServices : IServiceManager
{
    public List<string> Restarted { get; } = [];
    public string? FailWith { get; set; }

    public Task<ServiceState> GetStateAsync(string service, CancellationToken cancellation) => Task.FromResult(State);

    public ServiceState State { get; set; } = ServiceState.Running;

    public Task<string> DescribeAsync(string service, CancellationToken cancellation) => Task.FromResult($"{service} is fine");

    public Task RestartAsync(string service, CancellationToken cancellation)
    {
        Restarted.Add(service);
        return FailWith is null ? Task.CompletedTask : throw new ProcessFailedException(FailWith);
    }

    public List<string> Stopped { get; } = [];

    public Task StopAsync(string service, CancellationToken cancellation)
    {
        Stopped.Add(service);
        return Task.CompletedTask;
    }
}

/// <summary>Gives prepared answers in order and remembers the prompts.</summary>
internal sealed class ScriptedModel(params string[] answers) : ILanguageModel
{
    private readonly Queue<string> _answers = new(answers);

    public List<LlmRequest> Requests { get; } = [];
    public int ContextTokens { get; init; }

    public TokenUse? Use { get; init; }

    public Task<LlmAnswer> AnswerAsync(LlmRequest request, CancellationToken cancellation)
    {
        Requests.Add(request);
        return _answers.TryDequeue(out var answer) ? Task.FromResult(new LlmAnswer(answer, Use)) : throw new LlmException("The script is over.");
    }
}

internal sealed class FakeProbe(string name, string output) : IProbe
{
    public string Name => name;
    public string Description => "A check";
    public IReadOnlyList<Parameter> Parameters => [];

    public Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) => Task.FromResult(output);
}

internal sealed class FakeNotifier : INotifier
{
    public List<(string Headline, bool AskApproval)> Sent { get; } = [];

    public void Notify(Incident incident, string headline, bool askApproval) => Sent.Add((headline, askApproval));
}

internal sealed class FakeFirewall : IFirewall
{
    public HashSet<string> Blocked { get; } = [];
    public bool Refuse { get; set; }

    /// <summary>As when the program is not installed.</summary>
    public bool IsMissing { get; set; }

    public string? Problem => IsMissing ? "not installed" : null;

    public Task BlockAsync(System.Net.IPAddress address, CancellationToken cancellation) =>
        IsMissing ? throw new Guardkeep.Platform.ProcessFailedException("Cannot start iptables", notStarted: true) : Refuse ? throw new ActionFailedException("no") : Task.FromResult(Blocked.Add(address.ToString()));

    public Task UnblockAsync(System.Net.IPAddress address, CancellationToken cancellation) => IsMissing ? throw new Guardkeep.Platform.ProcessFailedException("Cannot start iptables", notStarted: true) : Task.FromResult(Blocked.Remove(address.ToString()));
}

/// <summary>A folder that is gone after the test.</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("guardkeep-test-").FullName;

    public string File(string name, string content = "x", double ageDays = 0)
    {
        var path = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        System.IO.File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 23, 8, 0, 0, DateTimeKind.Utc).AddDays(-ageDays));
        return path;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}

internal static class Args
{
    public static Dictionary<string, string> Of(params (string Name, string Value)[] values) => values.ToDictionary(v => v.Name, v => v.Value);
}

internal sealed class FakeAttacks : IAttackReader
{
    public IReadOnlyList<Attack>? Found { get; set; } = [];

    public Task<IReadOnlyList<Attack>> ReadAsync(CancellationToken cancellation) => Found is { } found ? Task.FromResult(found) : Task.FromException<IReadOnlyList<Attack>>(new ProcessFailedException("The journal cannot be read."));
}

internal sealed class FakeChanges : Security.IChanges
{
    public Task<IReadOnlyList<Security.ServerChange>> ListAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<Security.ServerChange>>([]);

    public Task<bool> UndoAsync(string id, CancellationToken cancellation) => Task.FromResult(false);
}
