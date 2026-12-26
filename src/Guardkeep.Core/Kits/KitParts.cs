using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Guardkeep.Actions;
using Guardkeep.Platform;
using Guardkeep.Probes;
using Guardkeep.Watches;

namespace Guardkeep.Kits;

/// <summary>Runs the programs of kits, on the server or in a container.</summary>
public sealed class KitRunner(IProcessRunner runner, DockerClient docker)
{
    private readonly FreeRunner _free = new(runner);

    /// <summary>An action may have to write where the helper cannot, such as in a home folder.</summary>
    public Task<ProcessResult> ChangeAsync(KitPlace place, IReadOnlyList<string> command, int timeoutSeconds, CancellationToken cancellation) => place.Use.In.Length > 0
        ? RunAsync(place, command, timeoutSeconds, cancellation) : _free.RunAsync(place.RunAs, command, TimeSpan.FromSeconds(timeoutSeconds), cancellation, place.Use.Environment);

    public async Task<ProcessResult> RunAsync(KitPlace place, IReadOnlyList<string> command, int timeoutSeconds, CancellationToken cancellation)
    {
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        if (place.Use.In.Length > 0) 
        {
            var container = ServiceNames.Plain(place.Use.In);
            var environment = place.Kit.Environment.Count == 0 ? place.Use.Environment : EnvironmentOf(place, await docker.InspectAsync(container, cancellation));
            return await docker.RunAsync(container, place.RunAs, command, timeout, cancellation, environment);
        }

        var own = place.Use.Environment;
        if (place.RunAs.Length > 0 && OperatingSystem.IsLinux())
        {
            command = ["runuser", "-u", place.RunAs, "--", .. command];
            // runuser keeps the one of root, where the account may not even look.
            if (HomeOf(place.RunAs) is { } home && !own.ContainsKey("HOME")) own = new Dictionary<string, string>(own) { ["HOME"] = home };
        }

        return await runner.RunAsync(command[0], command.Skip(1).ToList(), timeout, cancellation, workingDirectory: OperatingSystem.IsLinux() ? "/" : null, environment: own);
    }

    private static string? HomeOf(string account) => File.ReadLines("/etc/passwd").Select(l => l.Split(':')).FirstOrDefault(p => p.Length > 5 && p[0] == account)?[5];

    /// <summary>The place with what its container says about options that the settings leave out, such as the user of the database.</summary>
    public async Task<KitPlace> CompleteAsync(KitPlace place, CancellationToken cancellation) =>
        place.Use.In.Length > 0 && place.Kit.Options.Any(o => o.FromEnvironment.Length > 0 && !place.Use.Options.ContainsKey(o.Name))
            ? place with { Found = OptionsOf(place.Kit, await docker.InspectAsync(ServiceNames.Plain(place.Use.In), cancellation)) } : place;

    internal static Dictionary<string, string> OptionsOf(Kit kit, JsonNode? container)
    {
        var own = Variables(container);
        return kit.Options.Where(o => o.FromEnvironment.Length > 0 && own.GetValueOrDefault(o.FromEnvironment) is { } value && KitFiles.IsAllowed(value, o.Allowed)).ToDictionary(o => o.Name, o => own[o.FromEnvironment]);
    }

    private static Dictionary<string, string> Variables(JsonNode? container) =>
        (container?["Config"]?["Env"] as JsonArray ?? []).Select(e => e?.ToString().Split('=', 2)).OfType<string[]>().Where(e => e.Length == 2).DistinctBy(e => e[0]).ToDictionary(e => e[0], e => e[1]);

    /// <summary>What the settings say comes first. The rest is what the container was started with.</summary>
    internal static Dictionary<string, string> EnvironmentOf(KitPlace place, JsonNode? container)
    {
        var own = Variables(container);
        var values = new Dictionary<string, string>(place.Use.Environment);
        foreach (var variable in place.Kit.Environment)
            if (variable.From.Select(own.GetValueOrDefault).FirstOrDefault(v => v is { Length: > 0 }) is { } value) values.TryAdd(variable.Name, value);
        return values;
    }

    /// <exception cref="ProcessFailedException">The program failed.</exception>
    public async Task<string> ReadAsync(KitPlace place, KitCheck check, IReadOnlyDictionary<string, string>? values, CancellationToken cancellation)
    {
        place = await CompleteAsync(place, cancellation);
        var result = await RunAsync(place, place.Fill(check.Run, values), check.TimeoutSeconds, cancellation);
        return result.ExitCode == 0 ? result.Output : throw new ProcessFailedException($"{check.Run[0]} ended with exit code {result.ExitCode}. {Text.Truncate(result.Combined, 500)}");
    }
}

public static class KitParts
{
    /// <summary>The parameter that names the place.</summary>
    public const string On = "on";

    public static IEnumerable<IWatch> Watches(Settings settings, KitRunner runner) =>
        Watches(settings.KitPlaces, runner);

    public static IEnumerable<IWatch> Watches(IEnumerable<KitPlace> places, KitRunner runner) => places.SelectMany(p => p.Kit.Monitors.Where(m => p.Has(m.Name)).Select(m => new KitWatch(p, m, runner)));

    /// <returns>Why the application cannot be watched now, or null.</returns>
    public static async Task<string?> TryAsync(KitUse use, KitRunner runner, CancellationToken cancellation)
    {
        if (KitFiles.BuiltIn.FirstOrDefault(k => k.Name == use.Kit) is not { } kit) return $"there is no kit {use.Kit}.";
        if (Watches([new KitPlace(use, kit)], runner).FirstOrDefault() is not { } first) return null;
        try
        {
            await first.ReadAsync(cancellation);
            return null;
        }
        catch (Exception e) when (e is ProcessFailedException or IOException)
        {
            return Text.OneLine(e.Message, 300);
        }
    }

    public static IEnumerable<IProbe> Probes(Settings settings, KitRunner runner) =>
        settings.AllKitPlaces().GroupBy(p => p.Kit).SelectMany(g => g.Key.Checks.Select(c => (Check: c, Places: g.Where(p => p.Has(c.Name)).ToList()))).Where(c => c.Places.Count > 0)
        .Select(c => new KitProbe(c.Check, c.Places, runner));

    public static IEnumerable<IServerAction> Actions(Settings settings, KitRunner runner) =>
        settings.KitPlaces.GroupBy(p => p.Kit).SelectMany(g => g.Key.Actions.Select(a => (Action: a, Places: g.Where(p => p.Has(a.Name)).ToList()))).Where(a => a.Places.Count > 0)
        .Select(a => new KitServerAction(a.Action, a.Places, runner));

    public static string NameOf(Kit kit, string part) => $"{kit.Name}_{part}";

    /// <summary>The checks that belong to a problem of this place.</summary>
    public static IEnumerable<string> ChecksFor(KitPlace place) => place.Kit.Checks.Where(c => c.Parameters.Count == 0 && place.Has(c.Name)).Take(3).Select(c => NameOf(place.Kit, c.Name));

    internal static IReadOnlyList<Parameter> Parameters(IReadOnlyList<KitPlace> places, IReadOnlyList<KitParameter> own) =>
        [new(On, "Which one", places.Select(p => p.Name).ToList()), .. own.Select(p => new Parameter(p.Name, $"{p.Description} (allowed: {p.Allowed}{(p.SeenIn.Length > 0 ? $", and it must be the first word of a line of {NameOf(places[0].Kit, p.SeenIn)}" : "")})"))];

    /// <exception cref="RejectedException">A value is not allowed.</exception>
    internal static Dictionary<string, string> Check(IReadOnlyList<KitParameter> parameters, Arguments arguments)
    {
        foreach (var parameter in parameters)
            if (!KitFiles.IsAllowed(arguments[parameter.Name], parameter.Allowed))
                throw new RejectedException($"'{Text.OneLine(arguments[parameter.Name], 80)}' is not allowed for {parameter.Name}; it must match {parameter.Allowed}");
        return parameters.ToDictionary(p => p.Name, p => arguments[p.Name]);
    }
}

public sealed partial class KitWatch(KitPlace place, KitMonitor monitor, KitRunner runner) : IWatch
{
    [GeneratedRegex(@"-?\d+(\.\d+)?")]
    private static partial Regex Number();

    public string Id => $"kit:{place.Name}:{monitor.Name}";
    public TimeSpan Every => TimeSpan.FromMinutes(monitor.EveryMinutes);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var whole = await runner.CompleteAsync(place, cancellation);
        var result = await runner.RunAsync(whole, whole.Fill(monitor.Run), monitor.TimeoutSeconds, cancellation);
        return Judge(result);
    }

    internal WatchReading Judge(ProcessResult result)
    {
        var what = $"{place.Name}: {monitor.Title}";
        if (monitor.ExitCode)
        {
            if (result.ExitCode is not (0 or 1 or 2)) throw new ProcessFailedException($"{monitor.Run[0]} ended with exit code {result.ExitCode}. {Text.OneLine(result.Combined, 200)}");
            // After the bar come numbers for programs.
            var says = Text.OneLine(result.Combined.Split('|')[0].Trim(), 300) is { Length: > 0 } text ? text : $"exit code {result.ExitCode}";
            return new WatchReading(result.ExitCode == 0 ? [] : [new Finding("", $"{what}: {(result.ExitCode == 1 ? "warning" : "problem")}", says, monitor.Minutes)], [$"{what}: {says}"]);
        }

        if (result.ExitCode != 0) throw new ProcessFailedException($"{monitor.Run[0]} ended with exit code {result.ExitCode}. {Text.OneLine(result.Combined, 200)}");
        if (Number().Match(result.Output) is not { Success: true } match) throw new ProcessFailedException($"There is no number in the output: {Text.OneLine(result.Output, 100)}");
        var value = double.Parse(match.Value, CultureInfo.InvariantCulture);
        var limit = place.Use.Limits.TryGetValue(monitor.Name, out var own) ? own : (double?)null;
        var (above, below) = (monitor.Above is null ? null : limit ?? monitor.Above, monitor.Above is null ? limit ?? monitor.Below : monitor.Below);
        var line = string.Create(CultureInfo.InvariantCulture, $"{what}: {value:0.##}{Unit}");
        return new WatchReading(value > above || value < below
            ? [new Finding("", $"{what} is too {(value > above ? "high" : "low")}", string.Create(CultureInfo.InvariantCulture, $"{line}; the limit is {(value > above ? above : below):0.##}{Unit}{(monitor.Minutes > 0 ? $" for {monitor.Minutes:0.#} min" : "")}."), monitor.Minutes)] : [], [line]);
    }

    private string Unit => monitor.Unit is "" or "%" ? monitor.Unit : $" {monitor.Unit}";
}

public sealed class KitProbe(KitCheck check, IReadOnlyList<KitPlace> places, KitRunner runner) : IProbe
{
    public string Name => KitParts.NameOf(places[0].Kit, check.Name);
    public string Description => $"{places[0].Kit.Title}: {check.Description}";
    public IReadOnlyList<Parameter> Parameters => KitParts.Parameters(places, check.Parameters);

    public Task<string> RunAsync(Arguments arguments, CancellationToken cancellation) =>
        runner.ReadAsync(places.First(p => p.Name == arguments[KitParts.On]), check, KitParts.Check(check.Parameters, arguments), cancellation);
}

public sealed class KitServerAction(KitAction action, IReadOnlyList<KitPlace> places, KitRunner runner) : IServerAction
{
    private Kit Kit => places[0].Kit;

    public string Name => KitParts.NameOf(Kit, action.Name);
    public string Description => $"{Kit.Title}: {action.Description}";
    public bool IsRepeatable => action.Parameters.All(p => p.SeenIn.Length == 0);
    public IReadOnlyList<Parameter> Parameters => KitParts.Parameters(places, action.Parameters);
    public bool AlwaysAsks => action.Risk != "low";

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var place = await runner.CompleteAsync(places.First(p => p.Name == arguments[KitParts.On]), cancellation);
        var values = KitParts.Check(action.Parameters, arguments);
        var seen = new List<string>();
        foreach (var parameter in action.Parameters.Where(p => p.SeenIn.Length > 0))
        {
            // Asked again here, because what the caller says it saw proves nothing, and may be old.
            var lines = (await runner.ReadAsync(place, Kit.Checks.First(c => c.Name == parameter.SeenIn), null, cancellation)).Split('\n');
            seen.Add(lines.FirstOrDefault(l => l.Split(['|', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == values[parameter.Name])
                ?? throw new RejectedException($"{KitParts.NameOf(Kit, parameter.SeenIn)} does not show {values[parameter.Name]} now, so {Name} is not allowed for it."));
        }

        var command = place.Fill(action.Run, values);
        var where = place.Use.In.Length > 0 ? $"in the {ServiceNames.Describe(place.Use.In)}" : "on the server";
        var preview = $"{action.Description}, for {place.Name}.\nRuns {where}: {CustomCommandAction.Describe(command)}" + (action.Undo.Length > 0 ? $"\n{KitParts.NameOf(Kit, action.Undo)} takes it back." : "");
        return new ActionPlan(preview, async token =>
        {
            var result = await runner.ChangeAsync(place, command, action.TimeoutSeconds, token);
            var output = Text.Truncate(result.Combined, 1000);
            if (result.ExitCode != 0) throw new ActionFailedException($"{command[0]} ended with exit code {result.ExitCode}. {output}");
            if (action.Expect.Length > 0 && !Regex.IsMatch(result.Combined, action.Expect, RegexOptions.None, TimeSpan.FromSeconds(2))) throw new ActionFailedException($"It did not work. The answer was: {output}");
            return $"Done. {output}{await VerifyAsync(place, token)}";
        }) { Estimate = seen.Count > 0 ? Text.OneLine($"Now: {string.Join("; ", seen)}", 400) : "" };
    }

    private async Task<string> VerifyAsync(KitPlace place, CancellationToken cancellation)
    {
        if (action.Verify.Length == 0) return "";
        await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
        try
        {
            var now = Kit.Monitors.FirstOrDefault(m => m.Name == action.Verify) is { } monitor
                ? string.Join('\n', (await new KitWatch(place, monitor, runner).ReadAsync(cancellation)).Lines)
                : await runner.ReadAsync(place, Kit.Checks.First(c => c.Name == action.Verify), null, cancellation);
            return $"\nAfterwards: {Text.Truncate(now, 1000)}";
        }
        catch (ProcessFailedException e)
        {
            return $"\nWhether it helped could not be checked: {e.Message}";
        }
    }
}
