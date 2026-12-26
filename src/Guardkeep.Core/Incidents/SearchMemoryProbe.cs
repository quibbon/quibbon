using Guardkeep.Probes;

namespace Guardkeep.Incidents;

/// <summary>
/// Lets the LLM look something up in the memory, so that not all of it has to be in every question. What it finds is no evidence for an
/// action: a process or an address from an earlier time may be another one today.
/// </summary>
public sealed class SearchMemoryProbe(Memory? memory = null) : IProbe
{
    public const string CheckName = "search_memory";

    public string Name => CheckName;
    public string Description => "Looks up what is known from before: notes of the operator, and how other problems ended. The notes at the beginning are only a few of them. Use it when something may be normal here, or was perhaps solved before.";
    public IReadOnlyList<Parameter> Parameters => [new("words", "A few words to look for, such as the name of a service, program or website")];
    public bool IsOffered => memory is { IsForAi: true, Store.Content: var content } && (!content.Notes.IsEmpty || !content.Lessons.IsEmpty);

    public Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) => Task.FromResult(memory?.Find(arguments["words"]) ?? "");
}
