using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Quibbon.Platform;
using Quibbon.Probes;

namespace Quibbon.Watches;

/// <summary>Websites and application pools of IIS that have stopped. Its service goes on running then, and every visitor gets the error 503.</summary>
/// <param name="load">For tests: the settings of IIS.</param>
public sealed class IisWatch(IProcessRunner runner, Func<XDocument>? load = null) : IWatch
{
    public const string Name = "iis";

    public string Id => Name;
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        XDocument config;
        try
        {
            config = (load ?? Iis.Load)();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ProcessFailedException(e.Message);
        }

        var (pools, sites) = (await Iis.StatesAsync(runner, "apppool", cancellation), await Iis.StatesAsync(runner, "site", cancellation));
        var findings = new List<Finding>();
        foreach (var pool in Iis.Pools(config).Where(p => IsStopped(pools, p)).Order(StringComparer.Ordinal))
            findings.Add(new Finding($"pool-{pool}", $"The application pool {pool} of IIS has stopped", "Its websites answer every request with the error 503. IIS stops a pool when its program crashed several times within minutes, or when the password of its account is wrong. The event log says which."));
        foreach (var site in Iis.Sites(config).Where(s => s.StartsByItself && IsStopped(sites, s.Name)))
            findings.Add(new Finding($"site-{site.Name}", $"The website {site.Name} of IIS has stopped", "Nobody switched it off for good, so it should run. Often another program or website has taken its port."));
        return new WatchReading(findings, [string.Create(CultureInfo.InvariantCulture, $"IIS: {sites.Count(s => s.Value == "Started")} of {sites.Count} websites and {pools.Count(p => p.Value == "Started")} of {pools.Count} application pools run")]);
    }

    private static bool IsStopped(IReadOnlyDictionary<string, string> states, string name) => states.GetValueOrDefault(name) == "Stopped";
}

/// <summary>The websites and pools of IIS, and what Windows wrote about its pools.</summary>
public sealed class IisProbe(IProcessRunner runner) : IProbe
{
    public const string CheckName = "iis";

    public string Name => CheckName;
    public string Description => "The websites, applications and application pools of IIS with their states, its running worker processes, and the latest messages in the event log about pools that failed.";
    public IReadOnlyList<Parameter> Parameters => [];

    public async Task<string> RunAsync(Arguments arguments, CancellationToken cancellation)
    {
        var text = new StringBuilder();
        foreach (var (title, kind) in new[] { ("Websites", "site"), ("Application pools", "apppool"), ("Applications", "app"), ("Worker processes", "wp") })
            text.AppendLine(CultureInfo.InvariantCulture, $"{title}:").AppendLine(Text.Truncate(await AskAsync(Iis.Program, ["list", kind], cancellation), 3000)).AppendLine();
        // WAS starts and stops the pools. The others say why a program in one ended.
        text.AppendLine("Messages about the pools:").AppendLine(Text.Truncate(await AskAsync("wevtutil", ["qe", "System", "/q:*[System[Provider[@Name='Microsoft-Windows-WAS' or @Name='WAS'] and (Level=1 or Level=2 or Level=3)]]", "/c:10", "/rd:true", "/f:text"], cancellation), 4000)).AppendLine();
        text.AppendLine("Programs that crashed, and errors at the start of applications:").AppendLine(Text.Truncate(await AskAsync("wevtutil", ["qe", "Application", "/q:*[System[Provider[@Name='Application Error' or @Name='.NET Runtime' or @Name='IIS AspNetCore Module V2' or @Name='ASP.NET 4.0.30319.0'] and (Level=1 or Level=2)]]", "/c:6", "/rd:true", "/f:text"], cancellation), 5000));
        return text.ToString();
    }

    private async Task<string> AskAsync(string program, string[] arguments, CancellationToken cancellation)
    {
        try
        {
            return (await runner.RunAsync(program, arguments, TimeSpan.FromSeconds(20), cancellation)).Combined.Trim() is { Length: > 0 } output ? output : "nothing";
        }
        catch (ProcessFailedException e)
        {
            return e.Message;
        }
    }
}
