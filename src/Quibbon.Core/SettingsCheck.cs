using System.Net;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using Quibbon.Actions;
using Quibbon.Incidents;
using Quibbon.Kits;
using Quibbon.Owners;
using Quibbon.Platform;
using Quibbon.Security;

namespace Quibbon;

/// <summary>Finds mistakes in the settings before anything runs, in words an operator can act on.</summary>
public static class SettingsCheck
{
    private static readonly string[] Providers = ["openai", "claude", "claude-cli", "codex-cli", "hub", "none"];
    private static readonly string[] Modes = ["ask", "auto", "off"];
    private static readonly string[] AlwaysAsk = [AnyCommandAction.ActionName, "reboot_server", "stop_service", "end_process", "trim_container_log", "accept_change", AcceptFindingAction.ActionName, "lock_account", "disable_ssh_key", "end_session", "close_port", "isolate_container", UpdateContainerAction.ActionName, BlockRangeAction.ActionName];

    /// <summary>Says where a settings file is not valid, for the person who has to correct it. It does not repeat the text there, which may be a password.</summary>
    public static string Explain(Exception problem)
    {
        var cause = problem;
        while (cause is not JsonException && cause.InnerException is { } inner) cause = inner;
        return cause is JsonException { LineNumber: { } line, BytePositionInLine: { } column }
            ? $"{problem.Message}\nThe mistake is at line {line + 1}, character {column + 1}, or just before it. Often a comma is missing at the end of the line above, or a quote or bracket is missing."
            : $"{problem.Message} {problem.InnerException?.Message}";
    }

    public static IReadOnlyList<string> Problems(Settings settings)
    {
        var problems = new List<string>();
        void Require(bool ok, string problem)
        {
            if (!ok) problems.Add(problem);
        }

        CheckDashboard(settings.Dashboard, Require);
        CheckPhone(settings, Require);
        CheckClientAccess(settings, Require);

        Require(settings.Monitor.IntervalSeconds is >= 5 and <= 3600, "monitor.intervalSeconds must be between 5 and 3600.");
        foreach (var service in settings.Monitor.Services)
            Require(ServiceNames.IsValid(service), $"monitor.services: '{service}' is not a valid name for a service, or for a container after docker:.");
        foreach (var site in settings.Monitor.Websites)
            Require(Uri.TryCreate(site.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https", $"monitor.websites: '{site.Url}' is not an http or https URL.");
        foreach (var site in settings.Monitor.Websites)
        {
            Require(site.Log.Length == 0 || settings.Diagnostics.Logs.Exists(l => l.Name == site.Log), $"monitor.websites '{site.Name}': log '{site.Log}' is not in diagnostics.logs.");
            Require(site.Service.Length == 0 || settings.Monitor.Services.Contains(site.Service), $"monitor.websites '{site.Name}': service '{site.Service}' is not in monitor.services.");
        }

        foreach (var disk in settings.Monitor.Disks)
        {
            var name = $"monitor.disks '{disk.Path}'";
            Require(Path.IsPathFullyQualified(disk.Path), $"{name}: path must be where the disk is mounted, such as {(OperatingSystem.IsWindows() ? "D:\\" : "/media/backup")}.");
            Require(settings.Monitor.Disks.Count(d => d.Is(disk.Path)) == 1, $"{name}: this disk is listed twice.");
            Require(disk.Percent is null or (> 0 and <= 100), $"{name}: percent must be between 0 and 100.");
            Require(disk.FreeGb is null or > 0, $"{name}: freeGb must be more than 0.");
            Require(disk.Minutes is null or >= 0, $"{name}: minutes cannot be negative.");
        }

        CheckWatches(settings.Monitor, Require);
        if (settings.Terminal.Enabled)
        {
            Require(OperatingSystem.IsLinux(), "terminal: it works on Linux only.");
            Require(settings.Terminal.Account.Length > 0 && KitFiles.IsAccount(settings.Terminal.Account) && settings.Terminal.Account != "root", "terminal.account must be the name of an ordinary account, not root. Use sudo in the terminal.");
            Require(settings.Terminal.IdleMinutes is >= 1 and <= 720, "terminal.idleMinutes must be between 1 and 720.");
            Require(!settings.Dashboard.AllowInsecureHttp, "terminal: not together with dashboard.allowInsecureHttp, because everybody on the way could read the token.");
        }

        Require(settings.Memory.Store == MemoryStores.None || MemoryStores.Known.ContainsKey(settings.Memory.Store), $"memory.store must be one of {string.Join(", ", MemoryStores.Known.Keys)}, or {MemoryStores.None}.");
        // A hub gets the whole memory in one message.
        Require(settings.Memory.NotesAtStart is >= 0 and <= 50, "memory.notesAtStart must be between 0 and 50.");
        Require(settings.Memory is { MaxNotes: >= 1 and <= 500, MaxLessons: >= 1 and <= 1000, KeepDays: >= 0 and <= 36500 }, "memory: maxNotes must be between 1 and 500, maxLessons between 1 and 1000, and keepDays between 0 and 36500.");
        Require(Unique(settings.Monitor.Websites.Select(w => w.Name)), "monitor.websites: every website needs its own name.");

        Require(settings.Llm.Provider.Length == 0 || Providers.Contains(settings.Llm.Provider), $"llm.provider must be one of {string.Join(", ", Providers)}.");
        if (settings.LlmProvider is "openai")
        {
            Require(Uri.TryCreate(settings.Llm.BaseUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https", "llm.baseUrl must be an http or https URL.");
            Require(settings.Llm.Model.Length > 0, "llm.model is missing.");
        }

        if (settings.Llm.Provider is "claude")
        {
            Require(settings.Llm.Model.Length > 0, "llm.model is missing.");
            Require(settings.Llm.ApiKey.Length > 0, "llm.apiKey is missing (or set QUIBBON_LLM__APIKEY).");
        }

        // cmd.exe parses the arguments of a batch file again, and they contain text from the servers of a hub.
        Require(Path.GetExtension(settings.Llm.CliPath).ToLowerInvariant() is not (".bat" or ".cmd"), "llm.cliPath cannot be a .bat or .cmd file. Give the path of the program itself, an .exe file.");
        Require(settings.Llm.MaxSteps is >= 2 and <= 50, "llm.maxSteps must be between 2 and 50.");
        Require(settings.Llm.ContextTokens is 0 or >= 4000 and <= 10_000_000, "llm.contextTokens must be 0 or at least 4000.");
        Require(settings.Llm.TimeoutSeconds is >= 5 and <= 3600, "llm.timeoutSeconds must be between 5 and 3600.");

        CheckNamed("diagnostics.logs", settings.Diagnostics.Logs, containers: true, Require);
        CheckNamed("diagnostics.directories", settings.Diagnostics.Directories, containers: false, Require);
        foreach (var log in settings.Attacks.Logs) Require(settings.Diagnostics.Logs.Exists(l => l.Name == log), $"attacks.logs: '{log}' is not in diagnostics.logs.");
        Require(settings.Attacks is { LoginsPerMinute: >= 2, LoginsPerDay: >= 2, RequestsPerTenSeconds: >= 10, MaxPerHour: >= 1 }, "attacks: loginsPerMinute and loginsPerDay must be at least 2, requestsPerTenSeconds at least 10, and maxPerHour at least 1.");
        CheckHarness(settings, Require);

        Require(Unique(settings.Automations.Select(a => a.Name)), "automations: every automation needs its own name.");
        foreach (var automation in settings.Automations)
        {
            foreach (var problem in AutomationSchedule.ProblemsOf(automation)) problems.Add($"automations '{automation.Name}': {problem}");
        }

        if (settings.Fleet.Enabled)
        {
            var hub = Peer.Parse(settings.Fleet.Hub);
            Require(hub is not null, "fleet.hub must be the id that the hub's dashboard shows, with or without address:port/ in front.");
        }

        Require(settings.Port is >= 1 and <= 65535, "port must be between 1 and 65535.");
        Require(Unique(settings.Devices.Select(d => d.Name)) && Unique(settings.Devices.Select(d => d.Id)), "devices: every PC needs its own name and id.");
        foreach (var device in settings.Devices)
        {
            Require(device.Name.Length > 0 && Peer.Parse(device.Id) is { HasAddress: false }, $"devices '{device.Name}': id must be the one that the viewer on the PC shows.");
            Require(device.Id != Peer.Parse(settings.Fleet.Hub)?.Id, $"devices '{device.Name}': this is the id of the hub.");
        }

        Require(settings.Devices.Count == 0 || settings.Dashboard.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase), "devices needs a dashboard.url with http, on 127.0.0.1. The viewer's connection is encrypted by itself.");
        Require(settings.Fleet.Access is "view" or "manage" or "owner", "fleet.access must be view, manage or owner.");
        CheckOwners(settings.Fleet, Require);
        Require(settings.Fleet.HubAwayMinutes is 0 or (>= 2 and <= 10080), "fleet.hubAwayMinutes must be between 2 and 10080, or 0 for no message.");
        var counting = settings.Hub.AiCounting;
        Require(new[] { counting.Input, counting.Output, counting.CacheRead, counting.CacheWrite, counting.CacheWriteLong, counting.LongFactor }.All(w => w is >= 0 and <= 1000) && counting is { Input: > 0, LongFactor: >= 1, LongFrom: >= 0 },
            "hub.aiCounting: every weight must be between 0 and 1000, input above 0, longFactor at least 1, and longFrom 0 or more.");
        Require(settings.Hub.MaxAnswersPerHour is >= 0 and <= 100_000, "hub.maxAnswersPerHour must be between 0 and 100000.");
        Require(settings.Hub.OfflineMinutes is >= 1 and <= 10080, "hub.offlineMinutes must be between 1 and 10080.");

        Require(!settings.Telegram.Enabled || settings.Telegram.ChatId != 0, "telegram.chatId is missing.");
        CheckAlerts(settings, Require);
        return problems;
    }

    private static void CheckOwners(FleetSettings fleet, Action<bool, string> require)
    {
        require(IsPage(fleet.ApprovalPage), "fleet.approvalPage must be an https address.");
        require(fleet.FirstList >= 0, "fleet.firstList must be 0 or more.");
        if (!fleet.NeedsOwner) return;
        var owners = fleet.Owners.Select(o => OwnerKey.Parse(o ?? "")).ToList();
        var approvers = fleet.Approvers.Select(o => OwnerKey.Parse(o ?? "")).ToList();
        require(!approvers.Contains(null), "fleet.approvers must only have lines of the approval page, such as max=ID.KEY.");
        var all = owners.Concat(approvers).OfType<OwnerKey>().ToList();
        require(owners.Count > 0 && !owners.Contains(null), "fleet.owners must have at least one line of the approval page, such as anna=ID.KEY, when fleet.access is owner.");
        require(all.DistinctBy(o => o.Id).Count() == all.Count && all.DistinctBy(o => o.Name).Count() == all.Count, "fleet.owners and fleet.approvers: every passkey needs its own name, and can be there once.");
    }

    private static bool IsPage(string address) => Uri.TryCreate(address, UriKind.Absolute, out var page) && (page.Scheme == Uri.UriSchemeHttps || (page.Scheme == Uri.UriSchemeHttp && page.Host == "localhost"));

    private static void CheckAlerts(Settings settings, Action<bool, string> require)
    {
        var email = settings.Email;
        if (email.Enabled)
        {
            require(email.Port is >= 1 and <= 65535 and not 465, "email.port must be between 1 and 65535, and not 465: Quibbon needs the port on which the mail server offers STARTTLS, usually 587.");
            require(MailAddress.TryCreate(email.From, out _), $"email.from: '{email.From}' is not an e-mail address.");
            require(email.To.Count > 0 && email.To.All(t => MailAddress.TryCreate(t, out _)), "email.to must be a list of e-mail addresses.");
            require(email.Encrypted || email.Password.Length == 0, "email.encrypted cannot be false with a password, which would then cross the network for all to read.");
        }

        require(Unique(settings.Webhooks.Select(w => w.Name)), "webhooks: every webhook needs its own name.");
        foreach (var hook in settings.Webhooks)
        {
            require(hook.Format is "json" or "slack" or "discord" or "ntfy", $"webhooks '{hook.Name}': format must be json, slack, discord or ntfy.");
            // The URL is often a secret, so it is not repeated here.
            var valid = Uri.TryCreate(hook.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https";
            require(valid, $"webhooks '{hook.Name}': url must be an http or https URL.");
            require(!valid || hook.Format != "ntfy" || !url!.AbsolutePath.EndsWith('/'), $"webhooks '{hook.Name}': url must end with the topic, such as https://ntfy.sh/my-topic.");
        }
    }

    private static void CheckWatches(MonitorSettings monitor, Action<bool, string> require)
    {
        foreach (var site in monitor.Websites) require(site.Status is 0 or (>= 100 and <= 599), $"monitor.websites '{site.Name}': status must be an HTTP status, such as 200.");
        foreach (var file in monitor.Changes.Files) require(Path.IsPathFullyQualified(file), $"monitor.changes.files '{file}': must be an absolute path.");
        require(monitor.History.Days is >= 7 and <= 365, "monitor.history.days must be between 7 and 365.");
        require(monitor.History.DiskFullDays is >= 0 and <= 30, "monitor.history.diskFullDays must be between 0 and 30.");
        require(!monitor.Changes.Ignore.Contains(""), "monitor.changes.ignore: a pattern is empty.");
        require(Unique(monitor.Backups.Select(b => b.Name)), "monitor.backups: every backup needs its own name.");
        foreach (var backup in monitor.Backups)
        {
            var name = $"monitor.backups '{backup.Name}'";
            require(Path.IsPathFullyQualified(backup.Path), $"{name}: path must be an absolute path.");
            require(backup.Files.All(f => f.Length > 0 && f.IndexOfAny(['/', '\\']) < 0), $"{name}: files must be file name patterns, such as shop-*.dump.");
            require(backup.MaxAgeHours > 0 && backup.MinKb >= 0, $"{name}: maxAgeHours must be more than 0, and minKb not negative.");
            require(backup.MinPercentOfPrevious is >= 0 and <= 100, $"{name}: minPercentOfPrevious must be between 0 and 100.");
            require(backup.Run.Count == 0 || backup.Run[0].Length > 0, $"{name}: run must start with a program.");
            require(KitFiles.IsAccount(backup.RunAs), $"{name}: '{backup.RunAs}' is not the name of an account.");
            require(backup.TimeoutMinutes is >= 1 and <= 1440, $"{name}: timeoutMinutes must be between 1 and 1440.");
            if (backup.Test is not { } test) continue;
            require(test.Database.Length > 0 ? test.Kit.Length + test.Image.Length == 0 : test.Kit.Length > 0 && test.Image.Length > 0, $"{name}: test needs either database, or kit and image.");
            require(test is { EveryDays: >= 0.04 and <= 366, MinRows: >= 0, MemoryMb: >= 256 and <= 262_144, TimeoutMinutes: >= 1 and <= 1440 }, $"{name}: test: everyDays must be between 0.04 and 366, minRows not negative, memoryMb at least 256, and timeoutMinutes between 1 and 1440.");
        }

        require(monitor.WebErrors is { Percent: >= 0 and <= 100, AtLeast: >= 1, Minutes: > 0 and <= 1440 }, "monitor.webErrors: percent must be between 0 and 100, atLeast at least 1, and minutes between 0 and 1440.");
        require(Unique(monitor.Values.Select(v => v.Name)), "monitor.values: every value needs its own name.");
        foreach (var value in monitor.Values)
        {
            var name = $"monitor.values '{value.Name}'";
            require(Uri.TryCreate(value.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https", $"{name}: '{value.Url}' is not an http or https URL.");
            require(value.Find.Length > 0, $"{name}: find must be the start of the line with the number.");
            require(value.Above is not null || value.Below is not null, $"{name}: set above or below.");
            require(value.Minutes >= 0, $"{name}: minutes cannot be negative.");
        }

        require(monitor.Certificates.Days >= 0, "monitor.certificates.days cannot be negative.");
        var system = monitor.System;
        require(system is { SecurityUpdateDays: >= 0, RebootDays: >= 0, InodePercent: >= 0 and <= 100, SwapPercent: >= 0 and <= 100 }, "monitor.system: days cannot be negative, and percentages must be between 0 and 100.");
        require(monitor.SqlServer is { BackupHours: >= 0, LogBackupHours: >= 0, BlockedSeconds: >= 0 }, "monitor.sqlServer: hours and seconds cannot be negative.");
        require(monitor.Security.IgnorePorts.All(p => p is >= 1 and <= 65535), "monitor.security.ignorePorts must be port numbers.");
        require(AutomationSchedule.ParseTime(monitor.Hardening.At) is not null, "monitor.hardening.at must be a time such as 03:30.");
        require(monitor.Containers is { RestartsPerHour: >= 0, LogMb: >= 0, ImageDays: >= 0, MemoryPercent: >= 0 and <= 100 }, "monitor.containers: numbers cannot be negative, and memoryPercent is at most 100.");
    }

    private static void CheckPhone(Settings settings, Action<bool, string> require)
    {
        if (!settings.Phone.Enabled) return;
        CheckEntrance(settings, "phone", settings.Phone, require);
        foreach (var phone in settings.Phones.Where(p => p.Account.Length > 0))
            require(phone.Account.Length == 32 && phone.Account.All(char.IsAsciiHexDigitLower), $"The account of the phone {phone.Name} is not an id. Remove the phone, and add it again with: quibbon add-phone {phone.Name} --for ACCOUNT");
    }

    private static void CheckClientAccess(Settings settings, Action<bool, string> require)
    {
        var clients = settings.ClientAccess;
        require(!settings.Hub.ForCustomers || (settings.Hub is { Enabled: true, AcceptCalls: true } && clients.Enabled), "hub.forCustomers needs hub.enabled, hub.acceptCalls and clientAccess, because customers add their servers and sign in there.");
        require(clients.Enabled || clients is { Certificate: "", Key: "", BehindPort: 0 }, "clientAccess has a certificate, a key or behindPort, but no url.");
        if (!clients.Enabled) return;
        CheckEntrance(settings, "clientAccess", clients, require);
        require(IsPage(clients.ApprovalPage), "clientAccess.approvalPage must be an https address.");
        require(settings.Hub.Enabled, "clientAccess is only for a hub. Set hub.enabled, or remove clientAccess.");
        require(PortOf(clients.Url) is not { } port || PortOf(settings.Phone.Url) != port, "clientAccess.url needs another port than phone.url.");
        if (clients.LocalPort is not { } local) return;
        require(local is >= 1024 and <= 65535, "clientAccess.behindPort must be between 1024 and 65535, such as 5444, or be left out.");
        require(local != settings.Port && new[] { clients.Url, settings.Phone.Url, settings.Dashboard.Url }.All(u => PortOf(u) != local),
            "clientAccess.behindPort needs a port of its own, which neither clientAccess.url, phone.url, the dashboard nor the port setting uses.");
    }

    private static int? PortOf(string address) => Uri.TryCreate(address, UriKind.Absolute, out var url) ? url.Port : null;

    private static void CheckEntrance(Settings settings, string section, EntranceAccess access, Action<bool, string> require)
    {
        var isUrl = Uri.TryCreate(access.Url, UriKind.Absolute, out var url) && url is { Scheme: "https", AbsolutePath: "/", Query: "", UserInfo: "", HostNameType: UriHostNameType.Dns } && url.Host.Contains('.', StringComparison.Ordinal);
        require(isUrl, $"{section}.url must be an https URL with a name and no path, such as https://sre.example.com:5443. Passkeys do not work with an IP address.");
        require(!isUrl || (url!.Port != settings.Port && PortOf(settings.Dashboard.Url) != url.Port), $"{section}.url needs a port of its own, which neither the dashboard nor the port setting uses.");
        foreach (var (name, path) in new[] { ("certificate", access.Certificate), ("key", access.Key) })
            require(Path.IsPathFullyQualified(path), $"{section}.{name} must be the full path of a PEM file.");
    }

    private static void CheckDashboard(DashboardSettings dashboard, Action<bool, string> require)
    {
        if (!Uri.TryCreate(dashboard.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            require(false, "dashboard.url must be an http or https URL.");
            return;
        }

        var loopback = url.IsLoopback || (IPAddress.TryParse(url.Host, out var ip) && IPAddress.IsLoopback(ip));
        require(loopback || url.Scheme == "https" || dashboard.AllowInsecureHttp,
            "dashboard.url is reachable from other machines over plain HTTP. Use a loopback address behind an HTTPS reverse proxy or an SSH tunnel, or set dashboard.allowInsecureHttp if you accept the risk.");
    }

    private static void CheckHarness(Settings settings, Action<bool, string> require)
    {
        var harness = settings.Harness;
        foreach (var (action, mode) in harness.Modes)
            require(Modes.Contains(mode), $"harness.modes.{action} must be ask, auto or off.");

        foreach (var action in AlwaysAsk.Concat(settings.KitPlaces.SelectMany(p => p.Kit.Actions.Where(a => a.Risk != "low").Select(a => KitParts.NameOf(p.Kit, a.Name)))).Distinct())
            require(harness.Modes.GetValueOrDefault(action) != "auto", $"harness.modes.{action} cannot be auto. A person has to approve it each time.");
        require(AutomationSchedule.ParseTime(harness.Reboot.From) is not null && AutomationSchedule.ParseTime(harness.Reboot.To) is not null, "harness.reboot: from and to must be times such as 03:00.");
        require(KitFiles.IsAccount(harness.AnyCommand.RunAs) && harness.AnyCommand.TimeoutSeconds is >= 1 and <= 3600, "harness.anyCommand: runAs must be the name of an account, and timeoutSeconds between 1 and 3600.");

        require(Unique(harness.Cleanup.Select(c => c.Name)), "harness.cleanup: every target needs its own name.");
        foreach (var target in harness.Cleanup)
        {
            require(Path.IsPathFullyQualified(target.Path) && Path.GetPathRoot(target.Path) != Path.TrimEndingDirectorySeparator(target.Path) && Path.GetPathRoot(target.Path) != target.Path,
                $"harness.cleanup '{target.Name}': path must be absolute and not a whole drive.");
            require(target.Pattern.Length > 0 && target.Pattern.IndexOfAny(['/', '\\']) < 0, $"harness.cleanup '{target.Name}': pattern must be a file name pattern, such as *.log.*");
            require(target.OlderThanDays >= 0, $"harness.cleanup '{target.Name}': olderThanDays cannot be negative.");
        }

        foreach (var entry in harness.Firewall.NeverBlock)
            require(IPNetwork.TryParse(entry, out _) || IPAddress.TryParse(entry, out _), $"harness.firewall.neverBlock: '{entry}' is not an address or a CIDR range.");
        require(harness.Firewall.MaxBlockHours is >= 1 and <= 8760, "harness.firewall.maxBlockHours must be between 1 and 8760.");

        require(Unique(harness.AppSettings.Select(s => s.Name)), "harness.appSettings: every setting needs its own name.");
        foreach (var setting in harness.AppSettings)
        {
            var name = $"harness.appSettings '{setting.Name}'";
            require(Path.IsPathFullyQualified(setting.File), $"{name}: file must be an absolute path.");
            require(setting.JsonPath.Length > 0 != setting.Match.Length > 0, $"{name}: set exactly one of jsonPath and match.");
            require(setting.Allowed.Length > 0 && IsRegex(setting.Allowed), $"{name}: allowed must be a regular expression for the permitted values.");
            require(setting.Match.Length == 0 || (IsRegex(setting.Match) && new Regex(setting.Match).GetGroupNames().Contains("value")), $"{name}: match must be a regular expression with a group named value.");
            require(setting.RestartService.Length == 0 || settings.Monitor.Services.Contains(setting.RestartService), $"{name}: restartService must be one of monitor.services.");
        }

        require(Unique(harness.Custom.Select(c => c.Name)), "harness.custom: every action needs its own name.");
        foreach (var custom in harness.Custom)
        {
            var name = $"harness.custom '{custom.Name}'";
            require(Regex.IsMatch(custom.Name, "^[a-z][a-z0-9_]{1,40}$"), $"{name}: the name must be lower case letters, digits and underscores.");
            require(custom.Command.Count > 0 && !custom.Command[0].Contains('{'), $"{name}: command must start with a fixed program.");
            require(custom.TimeoutSeconds is >= 1 and <= 3600, $"{name}: timeoutSeconds must be between 1 and 3600.");

            // cmd.exe parses the arguments of a batch file again, so a checked value could still turn into a second command there.
            var batch = custom.Command.Count > 0 && Path.GetExtension(custom.Command[0]).ToLowerInvariant() is ".bat" or ".cmd";
            require(!batch || custom.Parameters.Count == 0, $"{name}: a .bat or .cmd file cannot take parameters.");
            foreach (var parameter in custom.Parameters)
                require(parameter.Allowed.Length > 0 && IsRegex(parameter.Allowed), $"{name}: parameter '{parameter.Name}' needs an allowed regular expression.");
            require(custom.Parameters.All(p => p.Name != "server"), $"{name}: a parameter cannot be named server, because a hub uses that name.");
            var known = custom.Parameters.Select(p => p.Name).ToHashSet();
            foreach (Match placeholder in custom.Command.SelectMany(a => CustomCommandAction.Placeholder().Matches(a)))
                require(known.Contains(placeholder.Groups[1].Value), $"{name}: {placeholder.Value} has no matching parameter.");
        }
    }

    private static void CheckNamed(string where, List<NamedPath> paths, bool containers, Action<bool, string> require)
    {
        require(Unique(paths.Select(p => p.Name)), $"{where}: every entry needs its own name.");
        foreach (var path in paths)
            require(Path.IsPathFullyQualified(path.Path) || (containers && (Iis.IsLog(path.Path) || (ServiceNames.IsContainer(path.Path) && ServiceNames.IsValid(path.Path)))), $"{where} '{path.Name}': path must be absolute{(containers ? ", or docker: and the name of a container, or iis: and the name of a website" : "")}.");
    }

    private static bool Unique(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return names.All(name => name.Length > 0 && seen.Add(name));
    }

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
}
