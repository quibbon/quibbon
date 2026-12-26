namespace Guardkeep.Probes;

/// <summary>
/// A read-only check the LLM may ask for while it looks for the cause. A probe must never change anything, and may only read
/// what the settings name: it is how the LLM sees the server, and the only way.
/// </summary>
public interface IProbe
{
    string Name { get; }
    string Description { get; }
    IReadOnlyList<Parameter> Parameters { get; }

    /// <summary>False while there is nothing here that it could look at.</summary>
    bool IsOffered => true;

    /// <exception cref="RejectedException">The arguments are not allowed.</exception>
    Task<string> RunAsync(Arguments arguments, CancellationToken cancellation);
}

/// <summary>Runs probes by name, and cleans, redacts and shortens what they return before the LLM sees it.</summary>
public sealed class ProbeCatalog(Func<IReadOnlyList<IProbe>> probes)
{
    public const int MaxOutput = 8000;

    /// <summary>How the result of a check starts that could not do its work.</summary>
    public const string Failed = "The check failed: ";

    public ProbeCatalog(IEnumerable<IProbe> probes) : this(Fixed(probes))
    {
    }

    /// <summary>On a hub, the list changes with the servers that are connected.</summary>
    public IReadOnlyList<IProbe> All => probes().Where(p => p.IsOffered).ToList();

    private static Func<IReadOnlyList<IProbe>> Fixed(IEnumerable<IProbe> probes)
    {
        var all = probes.ToList();
        return () => all;
    }

    /// <exception cref="RejectedException">There is no such probe, or the arguments are not allowed.</exception>
    public async Task<string> RunAsync(string name, IReadOnlyDictionary<string, string> arguments, CancellationToken cancellation)
    {
        var probe = All.FirstOrDefault(p => p.Name == name) ?? throw new RejectedException($"There is no check '{Text.OneLine(name, 60)}'. Checks: {string.Join(", ", All.Select(p => p.Name))}.");
        string output;
        try
        {
            output = await probe.RunAsync(Arguments.Check(probe.Parameters, arguments), cancellation);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Platform.ProcessFailedException)
        {
            output = Failed + e.Message;
        }

        output = Redactor.Redact(Text.Clean(output)).Trim();
        return output.Length == 0 ? "(no output)" : output.Length <= MaxOutput ? output : string.Concat(output.AsSpan(0, MaxOutput / 4), "\n… (shortened) …\n", output.AsSpan(output.Length - MaxOutput * 3 / 4));
    }
}
