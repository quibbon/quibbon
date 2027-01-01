using System.Net;
using Quibbon.Actions;
using Quibbon.Platform;

namespace Quibbon.Attacks;

/// <summary>A log that can be searched for attacks.</summary>
/// <param name="Name">Its name in <c>diagnostics.logs</c>, or <c>docker:name</c> for a container that is not there.</param>
/// <param name="Requests">How many requests from the internet are in its last part.</param>
public sealed record FoundWebLog(string Name, int Requests);

/// <summary>Finds the logs with visitors from the internet. Behind a proxy, a web server only sees the address of the proxy, and its log is of no use here.</summary>
public sealed class WebLogFinder(Settings settings, LogReader logs, NeverBlock neverBlock)
{
    /// <param name="services">What runs here. The containers among them are tried too.</param>
    public async Task<IReadOnlyList<FoundWebLog>> FindAsync(IEnumerable<string> services, CancellationToken cancellation)
    {
        var named = settings.Diagnostics.Logs;
        var places = named.Select(l => (l.Name, l.Path)).Concat(services.Where(s => ServiceNames.IsContainer(s) && !named.Exists(l => l.Path == s)).Select(s => (Name: s, Path: s))).Concat(OfIis().Where(l => !named.Exists(n => n.Path.Equals(l, StringComparison.OrdinalIgnoreCase))).Select(l => (Name: l, Path: l)));
        var isProtected = neverBlock.For();
        var found = new List<FoundWebLog>();
        foreach (var (name, path) in places)
        {
            try
            {
                var requests = (await logs.ReadAsync(path, cancellation)).Count(l => WebLog.Read(l, TimeZoneInfo.Utc) is { } request && !isProtected(IPAddress.Parse(request.Address)));
                if (requests > 0) found.Add(new FoundWebLog(name, requests));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ProcessFailedException)
            {
                // It cannot be read, so it cannot be searched either.
            }
        }

        return found.OrderByDescending(l => l.Requests).ToList();
    }

    /// <summary>The logs of the websites of IIS, as places that <see cref="LogReader"/> knows.</summary>
    public static IReadOnlyList<string> OfIis()
    {
        try
        {
            return Iis.IsHere ? [.. Iis.Sites(Iis.Load()).Select(s => Iis.LogPrefix + s.Name)] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
