using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Guardkeep.Platform;

namespace Guardkeep.Kits;

/// <summary>
/// What Guardkeep has to know to look after one application: a file, so that a new one needs no code. A kit names fixed programs with fixed
/// arguments, and no shell reads them. So its actions stay inside the harness, and do not need <c>anyCommand</c>.
/// </summary>
public sealed record Kit
{
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public KitFind Find { get; init; } = new();

    /// <summary>The account for its programs on the server itself, unless the settings name another.</summary>
    public string RunAs { get; init; } = "";
    public IReadOnlyList<KitOption> Options { get; init; } = [];
    public IReadOnlyList<KitVariable> Environment { get; init; } = [];
    public IReadOnlyList<KitMonitor> Monitors { get; init; } = [];
    public IReadOnlyList<KitCheck> Checks { get; init; } = [];
    public IReadOnlyList<KitAction> Actions { get; init; } = [];

    /// <summary>For a database: how to try whether a dump of it can be restored.</summary>
    public KitRestore? Restore { get; init; }
}

/// <summary>
/// Runs in a container that exists only for the test and has no network, so <c>load</c> and <c>count</c> are lines for a shell. The dump is <c>/guardkeep/dump</c>, and
/// <c>{unpack}</c> stands for the program that writes it out unpacked.
/// </summary>
public sealed record KitRestore
{
    /// <summary>For the container.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Ends with 0 as soon as the database answers.</summary>
    public IReadOnlyList<string> Ready { get; init; } = [];

    /// <summary>Ends with 0 when all is loaded, with 20 for a damaged file, 21 for one without its end, and 22 when the database refused
    /// something. It then may write the line and the code of the first error, such as <c>120 42P01</c>. Other output is ignored.</summary>
    public IReadOnlyList<string> Load { get; init; } = [];

    /// <summary>Writes the number of rows of each table, one in a line.</summary>
    public IReadOnlyList<string> Count { get; init; } = [];
}

/// <summary>How the setup recognizes the application.</summary>
public sealed record KitFind
{
    /// <summary>Names of Docker images, without a registry and version.</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>With <c>{runAs}</c> in place of the account, for an application that has a service for each.</summary>
    public IReadOnlyList<string> Services { get; init; } = [];
}

/// <summary>A value that the settings may set, for <c>{name}</c> in the arguments.</summary>
public sealed record KitOption
{
    public string Name { get; init; } = "";
    public string Default { get; init; } = "";
    public string Allowed { get; init; } = "";

    /// <summary>Unless the settings say it, the value comes from this environment variable of the container.</summary>
    public string FromEnvironment { get; init; } = "";
}

/// <summary>
/// An environment variable for the programs, such as the one from which a client takes its password. Unlike an argument, it does not
/// show in the list of processes.
/// </summary>
public sealed record KitVariable
{
    public string Name { get; init; } = "";

    /// <summary>Takes the value of the first of these variables that the container has. The setup also reads them from a service.</summary>
    public IReadOnlyList<string> From { get; init; } = [];
}

/// <summary>A program whose answer tells whether something is wrong: a number with a limit, or the exit code.</summary>
public sealed record KitMonitor
{
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public IReadOnlyList<string> Run { get; init; } = [];

    /// <summary>A problem when the first number of the output is higher.</summary>
    public double? Above { get; init; }

    /// <summary>A problem when it is lower.</summary>
    public double? Below { get; init; }

    /// <summary>The exit code counts, as with the plugins of Nagios: 0 is fine, 1 a warning, 2 a problem, and the output says why.</summary>
    public bool ExitCode { get; init; }
    public string Unit { get; init; } = "";

    /// <summary>How long it must last.</summary>
    public double Minutes { get; init; }
    public double EveryMinutes { get; init; } = 1;
    public int TimeoutSeconds { get; init; } = 30;
}

/// <summary>Something that the LLM may look at. It must only read, and that is a promise of whoever wrote the kit.</summary>
public sealed record KitCheck
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Run { get; init; } = [];
    public IReadOnlyList<KitParameter> Parameters { get; init; } = [];
    public int TimeoutSeconds { get; init; } = 30;
}

public sealed record KitAction
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Run { get; init; } = [];
    public IReadOnlyList<KitParameter> Parameters { get; init; } = [];

    /// <summary><c>high</c> always asks a person, whatever the modes say. Only <c>low</c> may run by itself.</summary>
    public string Risk { get; init; } = "high";

    /// <summary>What the output must match, for programs that report a failure only there.</summary>
    public string Expect { get; init; } = "";

    /// <summary>The monitor or check of this kit that shows whether it helped.</summary>
    public string Verify { get; init; } = "";

    /// <summary>The action of this kit that takes it back.</summary>
    public string Undo { get; init; } = "";
    public int TimeoutSeconds { get; init; } = 120;
}

public sealed record KitParameter
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";

    /// <summary>A regular expression that the whole value must match.</summary>
    public string Allowed { get; init; } = "";

    /// <summary>A check of this kit. Right before the action, the value must be the first word of one of its lines.</summary>
    public string SeenIn { get; init; } = "";
}

/// <summary>A kit in the place where the settings use it.</summary>
public sealed record KitPlace(KitUse Use, Kit Kit)
{
    public string Name => Use.Name;

    /// <summary>Options that the settings leave out, and the container knows.</summary>
    public IReadOnlyDictionary<string, string> Found { get; init; } = new Dictionary<string, string>();

    public string RunAs => Use.RunAs.Length > 0 ? Use.RunAs : Use.In.Length > 0 ? "" : Kit.RunAs;

    public bool Has(string part) => !Use.Off.Contains(part);

    /// <summary>With the values in place of <c>{name}</c>. Each stays inside its argument.</summary>
    public IReadOnlyList<string> Fill(IReadOnlyList<string> run, IReadOnlyDictionary<string, string>? values = null) => run.Select(argument => KitFiles.Placeholder().Replace(argument, m =>
        values?.GetValueOrDefault(m.Groups[1].Value) ?? Use.Options.GetValueOrDefault(m.Groups[1].Value) ?? Found.GetValueOrDefault(m.Groups[1].Value) ?? Kit.Options.FirstOrDefault(o => o.Name == m.Groups[1].Value)?.Default ?? m.Value)).ToList();
}

/// <summary>Reads the kits: those inside Guardkeep, and those that an administrator put next to the settings.</summary>
public static partial class KitFiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict,
    };

    [GeneratedRegex(@"\{([a-zA-Z][a-zA-Z0-9_]*)\}")]
    internal static partial Regex Placeholder();

    [GeneratedRegex("^[a-z][a-z0-9_]{1,30}$")]
    private static partial Regex PartName();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex VariableName();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex PlaceName();

    public static string FolderFor(string settingsPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, "kits");

    /// <summary>The kits that come with Guardkeep.</summary>
    public static IReadOnlyList<Kit> BuiltIn { get; } = ReadBuiltIn();

    /// <summary>Finds the kit of every place in the settings.</summary>
    /// <returns>What is wrong with the kits or the places.</returns>
    public static IReadOnlyList<string> Load(Settings settings, string folder)
    {
        var (kits, problems) = Read(folder);
        var places = new List<KitPlace>();
        foreach (var use in settings.Kits)
        {
            var where = $"kits '{use.Name}'";
            if (kits.FirstOrDefault(k => k.Name == use.Kit) is not { } kit)
            {
                problems.Add($"{where}: there is no kit '{use.Kit}'. Kits: {string.Join(", ", kits.Select(k => k.Name))}. Others belong into {folder}.");
                continue;
            }

            if (!PlaceName().IsMatch(use.Name)) problems.Add($"{where}: the name must be small letters, digits and dashes.");
            if (places.Any(p => p.Name == use.Name)) problems.Add($"{where}: every use of a kit needs its own name.");
            if (use.In.Length > 0 && !(ServiceNames.IsContainer(use.In) && ServiceNames.IsValid(use.In))) problems.Add($"{where}: in must be docker: and the name of a container, or left out.");
            if (!IsAccount(use.RunAs)) problems.Add($"{where}: '{use.RunAs}' is not the name of an account.");
            foreach (var (name, value) in use.Options)
                if (kit.Options.FirstOrDefault(o => o.Name == name) is not { } option) problems.Add($"{where}: the kit has no option '{name}'. Options: {string.Join(", ", kit.Options.Select(o => o.Name))}.");
                else if (!IsAllowed(value, option.Allowed)) problems.Add($"{where}: the option {name} must match {option.Allowed}.");
            foreach (var name in use.Environment.Keys.Where(n => !VariableName().IsMatch(n))) problems.Add($"{where}: '{name}' is not the name of an environment variable.");
            foreach (var name in use.Limits.Keys.Where(n => !kit.Monitors.Any(m => m.Name == n && !m.ExitCode))) problems.Add($"{where}: the kit has no monitor '{name}' with a limit.");
            foreach (var name in use.Off.Where(n => !Parts(kit).Contains(n))) problems.Add($"{where}: the kit has nothing named '{name}'.");
            places.Add(new KitPlace(use, kit));
        }

        foreach (var backup in settings.Monitor.Backups.Where(b => b.Test is not null))
        {
            var test = backup.Test!;
            var where = $"monitor.backups '{backup.Name}': test";
            if (test.Kit.Length > 0 && kits.FirstOrDefault(k => k.Name == test.Kit)?.Restore is null) problems.Add($"{where}: the kit must be one of {string.Join(", ", kits.Where(k => k.Restore is not null).Select(k => k.Name))}.");
            // It may also have been added on the dashboard, which is not known yet.
            if (places.FirstOrDefault(p => p.Name == test.Database) is { } place && (place.Kit.Restore is null || place.Use.In.Length == 0)) problems.Add($"{where}: {test.Database} must be a database in a container. Otherwise, name a kit and an image.");
        }

        settings.KitPlaces = places;
        settings.KnownKits = kits;
        return problems;
    }

    /// <summary>All kits that could be used, and what is wrong with the files of the others.</summary>
    public static (List<Kit> Kits, List<string> Problems) Read(string folder)
    {
        var (kits, problems) = (BuiltIn.ToList(), new List<string>());
        if (!Directory.Exists(folder)) return (kits, problems);
        if (IsOpen(folder)) return (kits, [$"{folder} can be changed by others than its owner, so its kits are not used. Run: chmod go-w {folder}"]);
        foreach (var file in Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal))
        {
            // What a kit names runs with full rights.
            if (IsOpen(file))
            {
                problems.Add($"{file} can be changed by others than its owner, so it is not used. Run: chmod go-w {file}");
                continue;
            }

            try
            {
                var kit = Parse(File.ReadAllText(file));
                var wrong = Problems(kit);
                if (kits.Any(k => k.Name == kit.Name)) wrong = [.. wrong, $"there already is a kit named {kit.Name}. Give this one another name."];
                problems.AddRange(wrong.Select(p => $"{file}: {p}"));
                if (wrong.Count == 0) kits.Add(kit);
            }
            catch (JsonException e)
            {
                problems.Add($"{file} cannot be read: {e.Message}");
            }
        }

        return (kits, problems);
    }

    /// <exception cref="JsonException">This is not a kit.</exception>
    internal static Kit Parse(string json) => JsonSerializer.Deserialize<Kit>(json, Json) ?? throw new JsonException("The file is empty.");

    internal static IReadOnlyList<string> Problems(Kit kit)
    {
        var problems = new List<string>();
        void Require(bool ok, string problem)
        {
            if (!ok) problems.Add(problem);
        }

        Require(PartName().IsMatch(kit.Name), "name must be small letters, digits and underscores.");
        Require(IsAccount(kit.RunAs), "runAs is not the name of an account.");
        var names = Parts(kit).ToList();
        Require(names.All(n => PartName().IsMatch(n)) && names.Distinct().Count() == names.Count, "every monitor, check and action needs its own name of small letters, digits and underscores.");
        foreach (var option in kit.Options) Require(IsRegex(option.Allowed) && IsAllowed(option.Default, option.Allowed), $"the option '{option.Name}' needs an allowed regular expression, which its default matches.");

        foreach (var variable in kit.Environment) Require(VariableName().IsMatch(variable.Name) && variable.From.All(f => VariableName().IsMatch(f)), $"environment: '{variable.Name}' and its from must be names of environment variables.");

        foreach (var monitor in kit.Monitors)
        {
            Run(monitor.Name, monitor.Run, [], monitor.TimeoutSeconds);
            Require(monitor.Title.Length > 0, $"{monitor.Name}: title is missing.");
            Require(monitor.ExitCode != (monitor.Above is not null || monitor.Below is not null), $"{monitor.Name}: set above or below, or exitCode.");
            Require(monitor.EveryMinutes is >= 0.25 and <= 1440 && monitor.Minutes >= 0, $"{monitor.Name}: everyMinutes must be between 0.25 and 1440, and minutes not negative.");
        }

        foreach (var check in kit.Checks)
        {
            Run(check.Name, check.Run, check.Parameters, check.TimeoutSeconds);
            Require(check.Description.Length > 0, $"{check.Name}: description is missing.");
            Require(check.Parameters.All(p => p.SeenIn.Length == 0), $"{check.Name}: seenIn is only for actions.");
        }

        foreach (var action in kit.Actions)
        {
            Run(action.Name, action.Run, action.Parameters, action.TimeoutSeconds);
            Require(action.Description.Length > 0, $"{action.Name}: description is missing.");
            Require(action.Risk is "low" or "high", $"{action.Name}: risk must be low or high.");
            Require(action.Expect.Length == 0 || IsRegex(action.Expect), $"{action.Name}: expect must be a regular expression.");
            Require(action.Verify.Length == 0 || kit.Monitors.Any(m => m.Name == action.Verify) || kit.Checks.Any(c => c.Name == action.Verify && c.Parameters.Count == 0), $"{action.Name}: verify must be a monitor, or a check without parameters.");
            Require(action.Undo.Length == 0 || kit.Actions.Any(a => a.Name == action.Undo && a != action), $"{action.Name}: undo must be another action.");
            foreach (var parameter in action.Parameters)
                Require(parameter.SeenIn.Length == 0 || kit.Checks.Any(c => c.Name == parameter.SeenIn && c.Parameters.Count == 0), $"{action.Name}: seenIn of '{parameter.Name}' must be a check without parameters.");
        }

        if (kit.Restore is { } restore)
            Require(new[] { restore.Ready, restore.Load, restore.Count }.All(r => r is { Count: > 0 } && r[0] is { Length: > 0 }) && restore.Environment.Keys.All(k => VariableName().IsMatch(k)), "restore needs ready, load and count, and names of environment variables.");
        return problems;

        void Run(string name, IReadOnlyList<string> run, IReadOnlyList<KitParameter> parameters, int timeout)
        {
            Require(run.Count > 0 && run[0].Length > 0 && !run[0].Contains('{', StringComparison.Ordinal), $"{name}: run must start with a fixed program.");
            Require(run.Count == 0 || Path.GetExtension(run[0]).ToLowerInvariant() is not (".bat" or ".cmd"), $"{name}: a .bat or .cmd file cannot be used, because Windows reads its arguments like a command line.");
            Require(timeout is >= 1 and <= 3600, $"{name}: timeoutSeconds must be between 1 and 3600.");
            foreach (var parameter in parameters)
            {
                Require(PartName().IsMatch(parameter.Name) && parameter.Name is not (KitParts.On or "server"), $"{name}: '{parameter.Name}' cannot be the name of a parameter.");
                Require(parameter.Allowed.Length > 0 && IsRegex(parameter.Allowed), $"{name}: parameter '{parameter.Name}' needs an allowed regular expression.");
                Require(kit.Options.All(o => o.Name != parameter.Name), $"{name}: '{parameter.Name}' is already the name of an option.");
            }

            var known = parameters.Select(p => p.Name).Concat(kit.Options.Select(o => o.Name)).ToHashSet();
            foreach (var unknown in run.SelectMany(a => Placeholder().Matches(a)).Where(m => !known.Contains(m.Groups[1].Value))) problems.Add($"{name}: {unknown.Value} is neither a parameter nor an option.");
        }
    }

    public static bool IsAllowed(string value, string allowed) => !value.Any(char.IsControl) && Regex.IsMatch(value, $@"\A(?:{allowed})\z", RegexOptions.None, TimeSpan.FromSeconds(2));

    /// <summary>Also true for an empty name.</summary>
    public static bool IsAccount(string name) => name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') && !name.StartsWith('-');

    private static IEnumerable<string> Parts(Kit kit) => kit.Monitors.Select(m => m.Name).Concat(kit.Checks.Select(c => c.Name)).Concat(kit.Actions.Select(a => a.Name));

    private static bool IsOpen(string path) => !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;

    private static bool IsRegex(string pattern)
    {
        try
        {
            _ = new Regex(pattern);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static List<Kit> ReadBuiltIn()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith("kits/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Select(name =>
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            return Parse(reader.ReadToEnd());
        }).ToList();
    }
}
