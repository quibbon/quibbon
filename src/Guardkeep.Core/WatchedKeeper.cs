using System.Text.RegularExpressions;
using Guardkeep.Kits;
using Guardkeep.Platform;
using Guardkeep.Watches;

namespace Guardkeep;

/// <summary>
/// The side that decides, with the rights. The dashboard is not trusted: it can choose what is watched, and nothing else. What it adds may
/// be restarted, but never without a person, and not be stopped.
/// </summary>
/// <param name="tryKit">Says why an application cannot be watched now, or null.</param>
public sealed partial class WatchedKeeper(Settings settings, WatchedList list, IServiceManager services, Func<CancellationToken, Task<FoundHere>> look, Action<string, object> audit, Func<KitUse, CancellationToken, Task<string?>>? tryKit = null, RestoreTests? restores = null) : IWatched, IDisposable
{
    private const int Most = 200, MostName = 60, MostUrl = 500, MostText = 200, MostPath = 300, MostPatterns = 20;

    /// <summary>There are no backups here, and some of these never end.</summary>
    private static readonly string[] NoBackups = ["/proc", "/sys", "/dev", "/run", "/etc", "/boot", "/usr", "/bin", "/sbin", "/lib", "/lib64"];

    [GeneratedRegex(@"^(?!-)[A-Za-z0-9-]{1,63}(\.[A-Za-z0-9-]{1,63})*(:\d{1,5})?$")]
    private static partial Regex HostAndPort();

    private static readonly string[] Own = ["guardkeep", "guardkeep-helper"];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WatchedChoices Choices => list.Choices;

    public Task SyncAsync(CancellationToken cancellation) => Task.CompletedTask;

    public Task TestBackupAsync(string backup, string by, CancellationToken cancellation)
    {
        (restores ?? throw new RejectedException("This server cannot test backups.")).Want(backup);
        audit("restore_wanted", new { by, backup });
        return Task.CompletedTask;
    }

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
            if (!change.IsComplete) throw new RejectedException("The change is not complete.");
            var newLogs = change.Attacks is { On: true } attacks ? attacks.Logs.Except(settings.Attacks.Logs).ToList() : [];
            var found = change.Kits.Count > 0 || newLogs.Count > 0 ? await look(cancellation) : null;
            var next = Next(change, found?.Kits ?? []);
            List<string> doubts = [], lines = [];
            foreach (var name in newLogs)
            {
                // Only what the scan finds itself, or the settings file names. Otherwise the dashboard could say what is read.
                if (found!.WebLogs.FirstOrDefault(l => l.Name == name) is { } log) lines.Add($"The log of {ServiceNames.Plain(name)} has {log.Requests} requests from the internet.");
                else if (list.InFile.Logs.Exists(l => l.Name == name)) doubts.Add($"The log {name} has no requests from the internet that Guardkeep can read.");
                else throw new RejectedException($"'{Text.OneLine(name, 80)}' is not a web log of this server.");
            }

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

            foreach (var use in next.Kits.Where(k => !list.Choices.Kits.Any(o => o.Name == k.Name)))
                if (tryKit is not null && await tryKit(use, cancellation) is { } problem) doubts.Add($"{use.Name} cannot be read now: {problem}");
                else lines.Add($"{use.Name} can be read.");
            foreach (var backup in next.Backups.Where(b => !list.Choices.Backups.Contains(b)))
                try
                {
                    var reading = await new BackupWatch(backup.ToSettings(), TimeProvider.System).ReadAsync(cancellation);
                    if (reading.Findings is [var finding, ..]) doubts.Add($"{finding.Title}. {finding.Details}");
                    else lines.AddRange(reading.Lines.Select(l => $"{l}."));
                }
                catch (Exception e) when (e is ProcessFailedException or IOException)
                {
                    doubts.Add($"{backup.Path} cannot be read: {Text.OneLine(e.Message, 200)}");
                }

            if (change.IsTrial || (doubts.Count > 0 && !change.Anyway)) return new WatchedAnswer(list.Choices, doubts, lines);
            if (!next.Equals(list.Choices))
            {
                audit("watched_changed", new { by, change.Services, Websites = change.Websites.Select(w => new { w.Name, w.Url }), change.Disks, change.Kits, change.Certificates, change.Backups, change.Attacks, change.Remove, change.Restore, change.Hide });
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
    /// <param name="kits">The applications that are here.</param>
    private WatchedChoices Next(WatchedChange change, IReadOnlyList<KitUse> kits)
    {
        var (now, inFile) = (list.Choices, list.InFile);
        var (ofServices, ofWebsites, off) = (now.Services.ToList(), now.Websites.ToList(), now.Off.ToList());
        var (ofDisks, ofKits, ofCertificates, ofBackups) = (now.Disks.ToList(), now.Kits.ToList(), now.Certificates.ToList(), now.Backups.ToList());
        foreach (var key in change.Restore) off.Remove(key);
        foreach (var key in change.Remove)
        {
            var name = WatchedChange.NameOf(key);
            var kind = key[..^name.Length];
            var isOwn = kind switch
            {
                WatchedChange.OfService => ofServices.Remove(name),
                WatchedChange.OfWebsite => ofWebsites.RemoveAll(w => w.Name == name) > 0,
                WatchedChange.OfDisk => ofDisks.RemoveAll(d => d.Path == name) > 0,
                WatchedChange.OfKit => ofKits.RemoveAll(k => k.Name == name) > 0,
                WatchedChange.OfCertificate => ofCertificates.Remove(name),
                WatchedChange.OfBackup => ofBackups.RemoveAll(b => b.Name == name) > 0,
                _ => false,
            };
            // Its certificate goes with it.
            if (isOwn && kind == WatchedChange.OfWebsite) off.Remove(WatchedChange.OfCertificate + name);
            if (isOwn) continue;
            if (kind == WatchedChange.OfKit && settings.Kits.Exists(k => k.Name == name)) throw new RejectedException($"{name} is in the settings file (kits), with its actions. It can only be removed there.");
            if (!IsNamed(key)) throw new RejectedException($"'{Text.OneLine(key, 80)}' is not watched.");
            if (!off.Contains(key)) off.Add(key);
        }

        var hidden = now.Hidden.ToList();
        foreach (var key in change.Hide)
        {
            if (!off.Contains(key)) throw new RejectedException($"'{Text.OneLine(key, 80)}' is still watched, or not in the list.");
            // Without a trace, unless it would be watched again then.
            if (IsNamed(key)) hidden.Add(key);
            else off.Remove(key);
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

        foreach (var disk in change.Disks)
        {
            if (disk.Path.Length > MostPath || !Path.IsPathFullyQualified(disk.Path) || Text.OneLine(disk.Path, MostPath) != disk.Path) throw new RejectedException($"'{Text.OneLine(disk.Path, 80)}' is not where a disk can be mounted.");
            if (disk.Percent is not (null or (> 0 and <= 100))) throw new RejectedException("The limit must be between 0 and 100 percent.");
            if (disk.FreeGb is not (null or (> 0 and <= 1_000_000))) throw new RejectedException("The space that must stay free must be more than 0 GB.");
            ofDisks.RemoveAll(d => d.ToSettings(null).Is(disk.Path));
            ofDisks.Add(disk);
        }

        foreach (var name in change.Kits)
        {
            // Only what the scan finds itself. Otherwise the dashboard could say which account runs a program, or where.
            var use = kits.FirstOrDefault(k => k.Name == name) ?? throw new RejectedException($"'{Text.OneLine(name, 80)}' was not found on this server.");
            if (settings.Kits.Exists(k => k.Name == name) || ofKits.Exists(k => k.Name == name)) throw new RejectedException($"There is already an application named {name}.");
            ofKits.Add(use);
        }

        foreach (var given in change.Certificates)
        {
            var name = given.Trim().ToLowerInvariant();
            if (!HostAndPort().IsMatch(name) || !Uri.TryCreate($"https://{name}/", UriKind.Absolute, out _)) throw new RejectedException($"'{Text.OneLine(name, 80)}' is not a name such as mail.example.com:993.");
            if (ofCertificates.Contains(name) || inFile.Websites.Exists(w => w.Name == name) || ofWebsites.Exists(w => w.Name == name)) throw new RejectedException($"The certificate of {name} is watched already.");
            ofCertificates.Add(name);
        }

        foreach (var given in change.Backups)
        {
            var backup = given with { Name = given.Name.Trim(), Path = given.Path.Trim(), Files = given.Files.Select(f => f.Trim()).Where(f => f.Length > 0).ToList() };
            if (backup.Name.Length is 0 or > MostName || Text.OneLine(backup.Name, MostName) != backup.Name || backup.Name.Contains(':', StringComparison.Ordinal)) throw new RejectedException($"A backup needs a name of at most {MostName} characters, without a colon.");
            CheckFolder(backup.Path);
            if (backup.Files.Count > MostPatterns || backup.Files.Any(f => f.Length > MostText || Text.OneLine(f, MostText) != f || f.IndexOfAny(['/', '\\']) >= 0)) throw new RejectedException("The files must be names or patterns such as shop-*.dump, without folders.");
            if (backup.MaxAgeHours is not (> 0 and <= 10_000)) throw new RejectedException("The hours must be between 0 and 10000.");
            if (backup.TestWith.Length > 0 && !settings.KitPlaces.Any(p => p.Name == backup.TestWith && CanTest(p.Use, p.Kit)) && !ofKits.Exists(u => u.Name == backup.TestWith && CanTest(u, KitFiles.BuiltIn.FirstOrDefault(k => k.Name == u.Kit))))
                throw new RejectedException($"'{Text.OneLine(backup.TestWith, 80)}' is not a watched database in a container that can be used for a test.");
            if (inFile.Backups.Exists(b => WatchedList.SameName(b.Name, backup.Name)) || ofBackups.Exists(b => WatchedList.SameName(b.Name, backup.Name))) throw new RejectedException($"There is already a backup named {backup.Name}.");
            ofBackups.Add(backup);
        }

        if (ofServices.Count + ofWebsites.Count + ofDisks.Count + ofKits.Count + ofCertificates.Count + ofBackups.Count > Most) throw new RejectedException($"At most {Most} entries can be added here.");
        return new WatchedChoices { Services = ofServices, Websites = ofWebsites, Disks = ofDisks, Kits = ofKits, Certificates = ofCertificates, Backups = ofBackups, Off = off, Hidden = hidden.Where(off.Contains).Distinct().ToList(), Attacks = change.Attacks is { } a ? a with { Logs = a.Logs.Distinct().ToList() } : now.Attacks, IsChosen = true };

        bool IsNamed(string key)
        {
            var name = WatchedChange.NameOf(key);
            return key[..^name.Length] switch
            {
                WatchedChange.OfService => inFile.Services.Contains(name),
                WatchedChange.OfWebsite => inFile.Websites.Exists(w => w.Name == name),
                WatchedChange.OfCertificate => inFile.Websites.Exists(w => w.Name == name) || ofWebsites.Exists(w => w.Name == name),
                WatchedChange.OfBackup => inFile.Backups.Exists(b => b.Name == name),
                _ => false,
            };
        }
    }

    private static bool CanTest(KitUse use, Kit? kit) => kit?.Restore is not null && use.In.Length > 0;

    /// <summary>The helper reads names, sizes and dates there, with full rights.</summary>
    private static void CheckFolder(string path)
    {
        if (path.Length > MostPath || !Path.IsPathFullyQualified(path) || Text.OneLine(path, MostPath) != path) throw new RejectedException($"'{Text.OneLine(path, 80)}' is not the full path of a folder.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full == Path.GetPathRoot(full) || (OperatingSystem.IsWindows() ? full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)
            : NoBackups.Any(n => full == n || full.StartsWith(n + "/", StringComparison.Ordinal))))
            throw new RejectedException($"{full} is not a folder for backups.");
    }
}
