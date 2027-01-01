using System.Text.Json;
using Quibbon.Attacks;
using Quibbon.Kits;
using Quibbon.Platform;
using Quibbon.Watches;

namespace Quibbon;

/// <summary>What was added to the settings file on the dashboard, and taken away from it.</summary>
public sealed record WatchedChoices
{
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<WatchedSite> Websites { get; init; } = [];
    public IReadOnlyList<WatchedDisk> Disks { get; init; } = [];

    /// <summary>Applications as the scan of the server found them. Nobody else can say what a kit runs and where.</summary>
    public IReadOnlyList<KitUse> Kits { get; init; } = [];

    /// <summary>Certificates of other things than the websites, as <c>host</c> or <c>host:port</c>.</summary>
    public IReadOnlyList<string> Certificates { get; init; } = [];
    public IReadOnlyList<WatchedBackup> Backups { get; init; } = [];

    /// <summary>What the settings file names and is not wanted, as in <see cref="WatchedChange.Remove"/>.</summary>
    public IReadOnlyList<string> Off { get; init; } = [];

    /// <summary>Those among <see cref="Off"/> that nobody wants to see in the list any more.</summary>
    public IReadOnlyList<string> Hidden { get; init; } = [];

    /// <summary>Null: as the settings file says.</summary>
    public WatchedAttacks? Attacks { get; init; }

    /// <summary>Whether a person looked through it once.</summary>
    public bool IsChosen { get; init; }

    internal bool IsComplete => Services is not null && Websites is not null && Disks is not null && Kits is not null && Certificates is not null && Backups is not null && Off is not null && Hidden is not null && Attacks is null or { Logs: not null };

    public bool Equals(WatchedChoices? other) => other is not null && JsonSerializer.Serialize(this) == JsonSerializer.Serialize(other);

    public override int GetHashCode() => HashCode.Combine(Services.Count, Websites.Count, Off.Count, IsChosen);
}

/// <summary>Whether to look for attacks in the logins, and in which web logs. See <see cref="AttackSettings"/>.</summary>
/// <param name="Logs">Names from <c>diagnostics.logs</c>, or containers as <c>docker:name</c>.</param>
public sealed record WatchedAttacks(bool On, IReadOnlyList<string> Logs);

/// <param name="Contains">Optional: a text that the page must contain.</param>
/// <param name="Service">Optional: the watched service that serves it.</param>
public sealed record WatchedSite(string Name, string Url, string Contains = "", string Service = "");

/// <summary>The limits of one disk, in place of those in the settings file. See <see cref="DiskSettings"/>.</summary>
public sealed record WatchedDisk(string Path)
{
    public bool Enabled { get; init; } = true;
    public double? Percent { get; init; }
    public double? FreeGb { get; init; }
    public bool Required { get; init; }

    internal DiskSettings ToSettings(DiskSettings? inFile) => new() { Path = Path, Enabled = Enabled, Percent = Percent, FreeGb = FreeGb, Required = Required, Minutes = inFile?.Minutes };
}

/// <summary>See <see cref="BackupSettings"/>. The program that makes a backup can only be named in the settings file.</summary>
public sealed record WatchedBackup(string Name, string Path)
{
    public IReadOnlyList<string> Files { get; init; } = [];
    public bool Recursive { get; init; }
    public double MaxAgeHours { get; init; } = 26;

    /// <summary>The watched database whose image is used to test the dumps, or empty for no test.</summary>
    public string TestWith { get; init; } = "";

    public BackupSettings ToSettings() => new() { Name = Name, Path = Path, Files = [.. Files], Recursive = Recursive, MaxAgeHours = MaxAgeHours, Test = TestWith is { Length: > 0 } ? new RestoreTestSettings { Database = TestWith } : null };
}

/// <summary>One change that a person made on the dashboard.</summary>
public sealed record WatchedChange
{
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<WatchedSite> Websites { get; init; } = [];

    /// <summary>Each replaces what was there for this disk.</summary>
    public IReadOnlyList<WatchedDisk> Disks { get; init; } = [];

    /// <summary>The names of applications that <see cref="IWatched.LookAsync"/> finds.</summary>
    public IReadOnlyList<string> Kits { get; init; } = [];
    public IReadOnlyList<string> Certificates { get; init; } = [];
    public IReadOnlyList<WatchedBackup> Backups { get; init; } = [];

    /// <summary>Null: no change. It replaces what was chosen before.</summary>
    public WatchedAttacks? Attacks { get; init; }

    /// <summary>One of the kinds below, and the name.</summary>
    public IReadOnlyList<string> Remove { get; init; } = [];

    /// <summary>The same, for what the settings file names and was removed before.</summary>
    public IReadOnlyList<string> Restore { get; init; } = [];

    /// <summary>The same, for what is not watched and should also leave the list.</summary>
    public IReadOnlyList<string> Hide { get; init; } = [];

    /// <summary>Also what does not work at the moment.</summary>
    public bool Anyway { get; init; }

    /// <summary>Only look whether it is allowed and works.</summary>
    public bool IsTrial { get; init; }

    public bool IsComplete => Full(Services) && Full(Websites) && Full(Disks) && Full(Kits) && Full(Certificates) && Full(Backups) && Full(Remove) && Full(Restore) && Full(Hide) && (Attacks is null || Full(Attacks.Logs))
        && Websites.All(w => w is { Name: not null, Url: not null, Contains: not null, Service: not null }) && Disks.All(d => d.Path is not null) && Backups.All(b => b is { Name: not null, Path: not null, TestWith: not null } && Full(b.Files));

    private static bool Full<T>(IReadOnlyList<T>? list) where T : class => list?.Contains(null!) == false;

    public const string OfService = "service:", OfWebsite = "website:", OfDisk = "disk:", OfKit = "kit:", OfCertificate = "certificate:", OfBackup = "backup:";

    /// <summary>What the key names, without its kind.</summary>
    public static string NameOf(string key) => key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..];
}

/// <param name="Doubts">What does not work at the moment. With one of them, nothing was changed, unless it was wanted anyway.</param>
/// <param name="Lines">What works, in words.</param>
public sealed record WatchedAnswer(WatchedChoices Choices, IReadOnlyList<string> Doubts, IReadOnlyList<string> Lines);

/// <summary>What runs on this server and could be watched.</summary>
/// <param name="Hosts">The names of websites. Nobody visited them yet.</param>
/// <param name="WebServer">The one service or container that serves them, if that is clear.</param>
public sealed record FoundHere(IReadOnlyList<string> Services, IReadOnlyList<string> Hosts, string? WebServer, IReadOnlyList<string> Notes)
{
    /// <summary>Applications that a kit knows.</summary>
    public IReadOnlyList<KitUse> Kits { get; init; } = [];
    public IReadOnlyList<FoundBackup> Backups { get; init; } = [];

    /// <summary>Services that run too and do not look important. They are only shown to a person who asks for them.</summary>
    public IReadOnlyList<RunningService> Others { get; init; } = [];

    /// <summary>Those that could be searched for attacks.</summary>
    public IReadOnlyList<FoundWebLog> WebLogs { get; init; } = [];

    /// <summary>Another program that watches for attacks here, or empty.</summary>
    public string AttackGuard { get; init; } = "";

    /// <summary>Without what the settings file or the dashboard names already, wanted or not.</summary>
    public FoundHere WithoutKnown(Settings settings)
    {
        var monitor = settings.Monitor;
        var hosts = monitor.KnownWebsites().Select(w => Uri.TryCreate(w.Url, UriKind.Absolute, out var url) ? url.Host : "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var backups = monitor.KnownBackups().ToList();
        // Windows does not care how the name of a service is written.
        var services = monitor.KnownServices().ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return this with
        {
            Services = Services.Where(s => !services.Contains(s)).ToList(),
            Others = Others.Where(s => !services.Contains(s.Name)).ToList(),
            Hosts = Hosts.Where(h => !hosts.Contains(h)).ToList(),
            Kits = Kits.Where(k => !settings.AllKitPlaces().Any(p => p.Use.Kit == k.Kit && p.Use.In == k.In && p.Use.RunAs == k.RunAs)).ToList(),
            // A folder is also covered by one above it, if that one looks into its folders.
            Backups = Backups.Where(f => !backups.Exists(b => IsIn(f.Backup.Path, b.Path, b.Recursive))).ToList(),
        };
    }

    private static bool IsIn(string folder, string other, bool below)
    {
        var how = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var (one, two) = (Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(other));
        return one.Equals(two, how) || (below && one.StartsWith(two + Path.DirectorySeparatorChar, how));
    }
}

/// <param name="Text">What is in the folder, in words.</param>
public sealed record FoundBackup(WatchedBackup Backup, string Text)
{
    /// <summary>Whether something still writes there.</summary>
    public bool IsRecent { get; init; }
}

/// <summary>Knows and changes what is watched, in this process or behind the helper.</summary>
public interface IWatched
{
    WatchedChoices Choices { get; }

    /// <summary>Takes over what the other side knows, if there is one.</summary>
    Task SyncAsync(CancellationToken cancellation);

    /// <exception cref="RejectedException">The change is not allowed.</exception>
    Task<WatchedAnswer> ChangeAsync(WatchedChange change, string by, CancellationToken cancellation);

    Task<FoundHere> LookAsync(CancellationToken cancellation);

    /// <summary>Has a backup restored for a test soon.</summary>
    /// <exception cref="RejectedException">It has no such test.</exception>
    Task TestBackupAsync(string backup, string by, CancellationToken cancellation);
}

/// <summary>
/// Puts the choices of the dashboard over those of the settings file. Everything else reads the lists in <see cref="MonitorSettings"/>
/// each time it needs them, so a change counts at once.
/// </summary>
public sealed class WatchedList
{
    private readonly Settings _settings;
    private readonly MonitorSettings _monitor;
    private readonly string? _path;
    private readonly Lock _lock = new();

    /// <param name="path">Null: nothing is kept.</param>
    public WatchedList(Settings settings, string? path)
    {
        (_settings, _monitor, _path) = (settings, settings.Monitor, path);
        _monitor.InFile ??= new WatchedInFile(_monitor.Services, _monitor.Websites, _monitor.Disks, _monitor.Backups, settings.Diagnostics.Logs, new WatchedAttacks(settings.Attacks.Enabled, settings.Attacks.Logs));
        Choices = (path is null || !_monitor.ChangeOnDashboard ? null : OwnFile.Read<WatchedChoices>(path)) is { IsComplete: true } kept ? kept : new WatchedChoices();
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

        var disks = Choices.Disks.Select(d => d.ToSettings(InFile.Disks.Find(f => f.Is(d.Path)))).ToList();
        _monitor.Disks = [.. InFile.Disks.Where(f => !disks.Exists(d => d.Is(f.Path))), .. disks];
        _monitor.ChosenDisks = disks;

        var backups = Choices.Backups.Where(b => !InFile.Backups.Exists(f => f.Name == b.Name)).ToList();
        _monitor.Backups = [.. InFile.Backups.Where(b => !off.Contains(WatchedChange.OfBackup + b.Name)), .. backups.Select(b => b.ToSettings())];

        _monitor.CertificatesOff = Choices.Off.Where(k => k.StartsWith(WatchedChange.OfCertificate, StringComparison.Ordinal)).Select(WatchedChange.NameOf).ToHashSet(StringComparer.Ordinal);
        _monitor.AddedCertificates = Choices.Certificates.Select(c => new WebsiteSettings { Name = c, Url = $"https://{c}/" }).ToList();
        ApplyAttacks();
        // A kit that a later version no longer has is left out.
        _settings.AddedKits = Choices.Kits.Where(u => !_settings.Kits.Exists(k => k.Name == u.Name)).Select(u => (Use: u, Kit: KitFiles.BuiltIn.FirstOrDefault(k => k.Name == u.Kit))).Where(p => p.Kit is not null).Select(p => new KitPlace(p.Use, p.Kit!)).ToList();
        _monitor.AddedWatches = [.. backups.Select(b => $"backup:{b.Name}"), .. backups.Select(b => $"{RestoreWatch.Name}:{b.Name}"), .. Choices.Certificates.Select(c => $"certificate:{c}"), .. newSites.Select(w => $"certificate:{w.Name}"), .. _settings.AddedKits.Select(k => $"kit:{k.Name}")];
    }

    /// <summary>A log that is gone from the settings file since then is left out.</summary>
    private void ApplyAttacks()
    {
        var chosen = Choices.Attacks ?? InFile.Attacks;
        var added = chosen.Logs.Where(l => (ServiceNames.IsContainer(l) || Iis.IsLog(l)) && !InFile.Logs.Exists(f => f.Name == l)).Distinct().ToList();
        // The AI needs the log too, to look into an attack.
        _settings.Diagnostics.AddedLogs = added.ToHashSet(StringComparer.Ordinal);
        _settings.Diagnostics.Logs = [.. InFile.Logs, .. added.Select(l => new NamedPath { Name = l, Path = l })];
        _settings.Attacks.Logs = chosen.Logs.Where(l => _settings.Diagnostics.Logs.Exists(n => n.Name == l)).ToList();
        _settings.Attacks.Enabled = chosen.On;
    }

    internal static bool SameName(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the settings file alone names.</summary>
public sealed record WatchedInFile(List<string> Services, List<WebsiteSettings> Websites, List<DiskSettings> Disks, List<BackupSettings> Backups, List<NamedPath> Logs, WatchedAttacks Attacks);
