using Guardkeep.Platform;

namespace Guardkeep;

/// <summary>What was added to the settings file on the dashboard, and taken away from it.</summary>
public sealed record WatchedChoices
{
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<WatchedSite> Websites { get; init; } = [];

    /// <summary>What the settings file names and is not wanted, as in <see cref="WatchedChange.Remove"/>.</summary>
    public IReadOnlyList<string> Off { get; init; } = [];

    /// <summary>Whether a person looked through it once.</summary>
    public bool IsChosen { get; init; }

    public bool Equals(WatchedChoices? other) => other is not null && IsChosen == other.IsChosen && Services.SequenceEqual(other.Services) && Websites.SequenceEqual(other.Websites) && Off.SequenceEqual(other.Off);

    public override int GetHashCode() => HashCode.Combine(Services.Count, Websites.Count, Off.Count, IsChosen);
}

/// <param name="Contains">Optional: a text that the page must contain.</param>
/// <param name="Service">Optional: the watched service that serves it.</param>
public sealed record WatchedSite(string Name, string Url, string Contains = "", string Service = "");

/// <summary>One change that a person made on the dashboard.</summary>
public sealed record WatchedChange
{
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<WatchedSite> Websites { get; init; } = [];

    /// <summary><c>service:</c> or <c>website:</c> and the name.</summary>
    public IReadOnlyList<string> Remove { get; init; } = [];

    /// <summary>The same, for what the settings file names and was removed before.</summary>
    public IReadOnlyList<string> Restore { get; init; } = [];

    /// <summary>Also what does not work at the moment.</summary>
    public bool Anyway { get; init; }

    /// <summary>Only look whether it is allowed and works.</summary>
    public bool IsTrial { get; init; }

    public const string OfService = "service:", OfWebsite = "website:";
}

/// <param name="Doubts">What does not work at the moment. With one of them, nothing was changed, unless it was wanted anyway.</param>
/// <param name="Lines">What works, in words.</param>
public sealed record WatchedAnswer(WatchedChoices Choices, IReadOnlyList<string> Doubts, IReadOnlyList<string> Lines);

/// <summary>What runs on this server and could be watched.</summary>
/// <param name="Hosts">The names of websites. Nobody visited them yet.</param>
/// <param name="WebServer">The one service or container that serves them, if that is clear.</param>
public sealed record FoundHere(IReadOnlyList<string> Services, IReadOnlyList<string> Hosts, string? WebServer, IReadOnlyList<string> Notes);

/// <summary>Knows and changes what is watched, in this process or behind the helper.</summary>
public interface IWatched
{
    WatchedChoices Choices { get; }

    /// <summary>Takes over what the other side knows, if there is one.</summary>
    Task SyncAsync(CancellationToken cancellation);

    /// <exception cref="RejectedException">The change is not allowed.</exception>
    Task<WatchedAnswer> ChangeAsync(WatchedChange change, string by, CancellationToken cancellation);

    Task<FoundHere> LookAsync(CancellationToken cancellation);
}

/// <summary>
/// Puts the choices of the dashboard over those of the settings file. Everything else reads <see cref="MonitorSettings.Services"/> and
/// <see cref="MonitorSettings.Websites"/> each time it needs them, so a change counts at once.
/// </summary>
public sealed class WatchedList
{
    private readonly MonitorSettings _monitor;
    private readonly string? _path;
    private readonly Lock _lock = new();

    /// <param name="path">Null: nothing is kept.</param>
    public WatchedList(Settings settings, string? path)
    {
        (_monitor, _path) = (settings.Monitor, path);
        _monitor.InFile ??= new WatchedInFile(_monitor.Services, _monitor.Websites);
        Choices = (path is null || !_monitor.ChangeOnDashboard ? null : OwnFile.Read<WatchedChoices>(path)) is { Services: not null, Websites: not null, Off: not null } kept ? kept : new WatchedChoices();
        Apply();
    }

    public WatchedChoices Choices { get; private set; }

    public WatchedInFile InFile => _monitor.InFile!;

    /// <summary>What is watched is no longer the same.</summary>
    public event Action? Changed;

    public void Set(WatchedChoices choices)
    {
        lock (_lock)
        {
            if (choices.Equals(Choices)) return;
            if (_path is not null) OwnFile.Write(_path, choices);
            Choices = choices;
            Apply();
        }

        Changed?.Invoke();
    }

    private void Apply()
    {
        var off = Choices.Off.ToHashSet(StringComparer.Ordinal);
        var ofFile = InFile.Services.Where(s => !off.Contains(WatchedChange.OfService + s)).ToList();
        var added = Choices.Services.Except(InFile.Services).ToList();
        List<string> services = [.. ofFile, .. added];
        var sites = InFile.Websites.Where(w => !off.Contains(WatchedChange.OfWebsite + w.Name)).ToList();
        var newSites = Choices.Websites.Where(w => !InFile.Websites.Exists(f => SameName(f.Name, w.Name))).Select(w => new WebsiteSettings
        {
            Name = w.Name, Url = w.Url, Contains = w.Contains, Service = services.Contains(w.Service) ? w.Service : "",
            // As for the other websites of the same web server.
            Log = w.Service.Length > 0 ? InFile.Websites.Find(f => f.Service == w.Service)?.Log ?? "" : "",
        }).ToList();

        // New lists, because others may be reading the old ones.
        _monitor.AddedServices = added.ToHashSet(StringComparer.Ordinal);
        _monitor.AddedWebsites = newSites.Select(w => w.Name).ToHashSet(StringComparer.Ordinal);
        _monitor.Services = services;
        _monitor.Websites = [.. sites, .. newSites];
    }

    internal static bool SameName(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the settings file alone names.</summary>
public sealed record WatchedInFile(List<string> Services, List<WebsiteSettings> Websites);

/// <summary>
/// The side that decides, with the rights. The dashboard is not trusted: it can choose what is watched, and nothing else. What it adds may
/// be restarted, but never without a person, and not be stopped.
/// </summary>
public sealed class WatchedKeeper(Settings settings, WatchedList list, IServiceManager services, Func<CancellationToken, Task<FoundHere>> look, Action<string, object> audit) : IWatched, IDisposable
{
    private const int Most = 200, MostName = 60, MostUrl = 500, MostText = 200;
    private static readonly string[] Own = ["guardkeep", "guardkeep-helper"];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WatchedChoices Choices => list.Choices;

    public Task SyncAsync(CancellationToken cancellation) => Task.CompletedTask;

    public Task<FoundHere> LookAsync(CancellationToken cancellation)
    {
        RequireAllowed();
        return look(cancellation);
    }

    public async Task<WatchedAnswer> ChangeAsync(WatchedChange change, string by, CancellationToken cancellation)
    {
        RequireAllowed();
        await _gate.WaitAsync(cancellation);
        try
        {
            var next = Next(change);
            List<string> doubts = [], lines = [];
            foreach (var name in next.Services.Except(settings.Monitor.Services))
            {
                var what = ServiceNames.Describe(name);
                switch (await services.GetStateAsync(name, cancellation))
                {
                    case ServiceState.NotFound:
                        throw new RejectedException($"There is no {what} on this server.");
                    case ServiceState.Running:
                        lines.Add($"The {what} is running.");
                        break;
                    case var state:
                        doubts.Add($"The {what} is not running now ({state.ToString().ToLowerInvariant()}).");
                        break;
                }
            }

            if (change.IsTrial || (doubts.Count > 0 && !change.Anyway)) return new WatchedAnswer(list.Choices, doubts, lines);
            if (!next.Equals(list.Choices))
            {
                audit("watched_changed", new { by, change.Services, Websites = change.Websites.Select(w => new { w.Name, w.Url }), change.Remove, change.Restore });
                list.Set(next);
            }

            return new WatchedAnswer(list.Choices, doubts, lines);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private void RequireAllowed()
    {
        if (!settings.Monitor.ChangeOnDashboard) throw new RejectedException("The settings of this server say that what is watched can only be changed there (monitor.changeOnDashboard).");
    }

    /// <summary>What the choices would be, checked as if it were a settings file.</summary>
    private WatchedChoices Next(WatchedChange change)
    {
        if (change is not { Services: not null, Websites: not null, Remove: not null, Restore: not null } || change.Services.Contains(null!) || change.Websites.Contains(null!)) throw new RejectedException("The change is not complete.");
        var (ofServices, ofWebsites, off) = (list.Choices.Services.ToList(), list.Choices.Websites.ToList(), list.Choices.Off.ToList());
        foreach (var key in change.Restore) off.Remove(key);
        foreach (var key in change.Remove)
        {
            var name = key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..];
            var isService = key.StartsWith(WatchedChange.OfService, StringComparison.Ordinal);
            var isOwn = isService ? ofServices.Remove(name) : key.StartsWith(WatchedChange.OfWebsite, StringComparison.Ordinal) && ofWebsites.RemoveAll(w => w.Name == name) > 0;
            if (isOwn) continue;
            if (isService ? !list.InFile.Services.Contains(name) : !key.StartsWith(WatchedChange.OfWebsite, StringComparison.Ordinal) || !list.InFile.Websites.Exists(w => w.Name == name))
                throw new RejectedException($"'{Text.OneLine(key, 80)}' is not watched.");
            if (!off.Contains(key)) off.Add(key);
        }

        foreach (var given in change.Services)
        {
            var name = given.Trim();
            if (!OperatingSystem.IsWindows() && !ServiceNames.IsContainer(name) && name.EndsWith(".service", StringComparison.Ordinal)) name = name[..^".service".Length];
            if (!ServiceNames.IsValid(name)) throw new RejectedException($"'{Text.OneLine(name, 80)}' is not a valid name for a {(ServiceNames.IsContainer(name) ? "container" : "service")}.");
            if (Own.Contains(name)) throw new RejectedException("Guardkeep cannot watch itself. A hub tells you when a server is away.");
            off.Remove(WatchedChange.OfService + name);
            if (!list.InFile.Services.Contains(name) && !ofServices.Contains(name)) ofServices.Add(name);
        }

        foreach (var given in change.Websites)
        {
            if (given is not { Name: not null, Url: not null, Contains: not null, Service: not null }) throw new RejectedException("The website is not complete.");
            var site = given with { Name = given.Name.Trim(), Url = given.Url.Trim(), Contains = given.Contains.Trim() };
            if (site.Name.Length is 0 or > MostName || Text.OneLine(site.Name, MostName) != site.Name) throw new RejectedException($"A website needs a name of at most {MostName} characters.");
            if (site.Url.Length > MostUrl || !Uri.TryCreate(site.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) throw new RejectedException($"'{Text.OneLine(site.Url, 80)}' is not an http or https address.");
            if (url.UserInfo.Length > 0) throw new RejectedException("The address must not contain a name or a password.");
            if (site.Contains.Length > MostText || Text.OneLine(site.Contains, MostText) != site.Contains) throw new RejectedException($"The text must fit on one line and have at most {MostText} characters.");
            if (list.InFile.Websites.Exists(w => WatchedList.SameName(w.Name, site.Name)) || ofWebsites.Exists(w => WatchedList.SameName(w.Name, site.Name))) throw new RejectedException($"There is already a website named {site.Name}.");
            ofWebsites.Add(site);
        }

        var all = list.InFile.Services.Where(s => !off.Contains(WatchedChange.OfService + s)).Concat(ofServices).ToHashSet(StringComparer.Ordinal);
        foreach (var site in change.Websites)
            if (site.Service.Length > 0 && !all.Contains(site.Service)) throw new RejectedException($"'{Text.OneLine(site.Service, 80)}' is not among the watched services.");
        if (ofServices.Count + ofWebsites.Count > Most) throw new RejectedException($"At most {Most} entries can be added here.");
        return new WatchedChoices { Services = ofServices, Websites = ofWebsites, Off = off, IsChosen = true };
    }
}
