using System.Xml;
using System.Xml.Linq;

namespace Quibbon.Platform;

/// <param name="LogFolder">Where its access log is, a new file each day.</param>
/// <param name="StartsByItself">Somebody who stops a site or a pool by hand switches this off. IIS, which stops a pool that crashes again and again, does not.</param>
public sealed record IisSite(int Id, string Name, string LogFolder, bool StartsByItself);

/// <summary>The web server of Windows.</summary>
public static class Iis
{
    public const string Service = "W3SVC";

    /// <summary>Begins the place of a log that is written by a site, such as <c>iis:Default Web Site</c>.</summary>
    public const string LogPrefix = "iis:";

    private static readonly string Folder = Path.Combine(Environment.SystemDirectory, "inetsrv");
    public static string Config { get; } = Path.Combine(Folder, "config", "applicationHost.config");
    public static string Program { get; } = Path.Combine(Folder, "appcmd.exe");

    /// <summary>Only administrators see its settings, and both parts of Quibbon have to get the same answer.</summary>
    public static bool IsHere => OperatingSystem.IsWindows() && File.Exists(Program);

    public static bool IsLog(string path) => path.StartsWith(LogPrefix, StringComparison.OrdinalIgnoreCase);

    /// <exception cref="IOException">The settings of IIS cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">They may not be read.</exception>
    public static XDocument Load()
    {
        try
        {
            return XDocument.Load(Config);
        }
        catch (XmlException e)
        {
            throw new IOException($"The settings of IIS cannot be read: {e.Message}", e);
        }
    }

    public static IReadOnlyList<IisSite> Sites(XDocument config)
    {
        var sites = config.Root?.Element("system.applicationHost")?.Element("sites");
        var usual = sites?.Element("siteDefaults")?.Element("logFile")?.Attribute("directory")?.Value ?? @"%SystemDrive%\inetpub\logs\LogFiles";
        return [.. (sites?.Elements("site") ?? []).Select(s => (Site: s, Id: (int?)s.Attribute("id") ?? 0, Name: s.Attribute("name")?.Value ?? "")).Where(s => s.Name.Length > 0).Select(s =>
            new IisSite(s.Id, s.Name, Path.Combine(Environment.ExpandEnvironmentVariables(s.Site.Element("logFile")?.Attribute("directory")?.Value ?? usual), $"W3SVC{s.Id}"), !IsOff(s.Site.Attribute("serverAutoStart"))))];
    }

    /// <summary>The pools that should run: nobody switched them off, and an application uses them.</summary>
    public static IReadOnlySet<string> Pools(XDocument config)
    {
        var host = config.Root?.Element("system.applicationHost");
        var usual = host?.Element("sites")?.Element("applicationDefaults")?.Attribute("applicationPool")?.Value ?? "DefaultAppPool";
        var used = (host?.Element("sites")?.Descendants("application") ?? []).Select(a => a.Attribute("applicationPool")?.Value ?? usual).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (host?.Element("applicationPools")?.Elements("add") ?? []).Where(p => !IsOff(p.Attribute("autoStart"))).Select(p => p.Attribute("name")?.Value ?? "").Where(used.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsOff(XAttribute? value) => value?.Value.Equals("false", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The names and states of all pools or sites.</summary>
    /// <param name="kind"><c>apppool</c> or <c>site</c>.</param>
    /// <exception cref="ProcessFailedException">IIS does not answer.</exception>
    public static async Task<IReadOnlyDictionary<string, string>> StatesAsync(IProcessRunner runner, string kind, CancellationToken cancellation)
    {
        var result = await runner.RunAsync(Program, ["list", kind, "/xml"], TimeSpan.FromSeconds(30), cancellation);
        if (result.ExitCode != 0) throw new ProcessFailedException($"IIS does not say how it is: {Text.OneLine(result.Combined, 200)}");
        return ReadStates(result.Output, kind);
    }

    /// <summary><c>&lt;APPPOOL APPPOOL.NAME="Shop" PipelineMode="Integrated" RuntimeVersion="v4.0" state="Started" /&gt;</c></summary>
    internal static IReadOnlyDictionary<string, string> ReadStates(string xml, string kind)
    {
        try
        {
            var tag = kind.ToUpperInvariant();
            return XDocument.Parse(xml.TrimStart('\uFEFF')).Descendants(tag).Where(e => e.Attribute($"{tag}.NAME") is not null).DistinctBy(e => e.Attribute($"{tag}.NAME")!.Value, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(e => e.Attribute($"{tag}.NAME")!.Value, e => e.Attribute("state")?.Value ?? "", StringComparer.OrdinalIgnoreCase);
        }
        catch (XmlException e)
        {
            throw new ProcessFailedException($"IIS gave an answer that cannot be read: {e.Message}");
        }
    }

    /// <summary>The folder with the log of a site.</summary>
    /// <param name="path">With <see cref="LogPrefix"/>.</param>
    /// <exception cref="IOException">There is no such site.</exception>
    public static string LogPattern(string path)
    {
        var name = path[LogPrefix.Length..];
        var site = (IsHere ? Sites(Load()) : []).FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new IOException($"IIS has no website '{Text.OneLine(name, 80)}'.");
        return Path.Combine(site.LogFolder, "*.log");
    }
}

/// <summary>Turns the log of IIS, whose columns are named in the file itself, into the format that other web servers write. So everything that reads those can read it too.</summary>
public static class W3cLog
{
    private const string Header = "#Fields:";

    public static bool IsHeader(string line) => line.StartsWith(Header, StringComparison.Ordinal);

    /// <param name="fields">The header that counts for the first lines.</param>
    public static IEnumerable<string> ToCombined(IEnumerable<string> lines, string fields)
    {
        var columns = Columns(fields);
        foreach (var line in lines)
        {
            // IIS writes it again after a restart, and the columns may be others then.
            if (IsHeader(line)) columns = Columns(line);
            else if (line.Length > 0 && line[0] != '#' && Convert(line, columns) is { } converted) yield return converted;
        }
    }

    private static Dictionary<string, int> Columns(string header) => header[Header.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((name, i) => (name, i)).DistinctBy(c => c.name, StringComparer.OrdinalIgnoreCase).ToDictionary(c => c.name, c => c.i, StringComparer.OrdinalIgnoreCase);

    private static string? Convert(string line, Dictionary<string, int> columns)
    {
        var values = line.Split(' ');
        if (values.Length != columns.Count) return null;
        string Of(string name) => columns.TryGetValue(name, out var i) ? values[i] : "-";
        // The time is in UTC.
        if (!DateTime.TryParseExact($"{Of("date")} {Of("time")}", "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at)) return null;
        var query = Of("cs-uri-query") is var q && q == "-" ? "" : $"?{q}";
        // In its columns, a space is a plus.
        var (agent, referer) = (Of("cs(User-Agent)").Replace('+', ' '), Of("cs(Referer)"));
        var more = string.Concat(Of("sc-substatus") is "-" or "0" ? "" : $" substatus={Of("sc-substatus")}", Of("time-taken") == "-" ? "" : $" ms={Of("time-taken")}");
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Of("c-ip")} - {Of("cs-username")} [{at:dd/MMM/yyyy:HH:mm:ss} +0000] \"{Quoted(Of("cs-method"))} {Quoted(Of("cs-uri-stem") + query)} HTTP/1.1\" {Of("sc-status")} {Of("sc-bytes")} \"{Quoted(referer)}\" \"{Quoted(agent)}\"{more}");
    }

    private static string Quoted(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
