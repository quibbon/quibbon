using Quibbon.Kits;
using Quibbon.Watches;

namespace Quibbon;

/// <summary>Everything the operator configures. It is only ever read from the settings file and the environment, never changed by the LLM.</summary>
public sealed class Settings
{
    public DashboardSettings Dashboard { get; set; } = new();

    /// <summary>Where the incidents and the dashboard token are kept, and without a helper also what it keeps. Empty: a system default.</summary>
    public string DataPath { get; set; } = "";

    /// <summary>Where the helper keeps the audit log, the blocks and the setting backups. The service must have no access. Empty: a system default.</summary>
    public string HelperDataPath { get; set; } = "";

    public MonitorSettings Monitor { get; set; } = new();
    public LlmSettings Llm { get; set; } = new();

    /// <summary>The provider that is used. When none is chosen, a server uses the LLM of its hub, and does without one if it has no hub.</summary>
    public string LlmProvider => Llm.Provider switch
    {
        // Settings from before there was a choice to make.
        "" when Llm.Model.Length > 0 => "openai",
        "" or "hub" => Fleet.Enabled ? "hub" : "none",
        _ => Llm.Provider,
    };
    public DiagnosticsSettings Diagnostics { get; set; } = new();
    public AttackSettings Attacks { get; set; } = new();
    public HarnessSettings Harness { get; set; } = new();
    public TelegramSettings Telegram { get; set; } = new();
    public EmailSettings Email { get; set; } = new();
    public List<WebhookSettings> Webhooks { get; set; } = [];

    /// <summary>Whether this server tells people about its problems itself, so that a hub need not do it.</summary>
    public bool AlertsItself => Telegram.Enabled || Email.Enabled || Webhooks.Count > 0 || (Phone.Enabled && Phones.Count > 0);
    public List<AutomationSettings> Automations { get; set; } = [];
    public UpdateSettings Updates { get; set; } = new();
    public MemorySettings Memory { get; set; } = new();
    public TerminalSettings Terminal { get; set; } = new();

    /// <summary>The applications that Quibbon looks after with a kit, each in one place.</summary>
    public List<KitUse> Kits { get; set; } = [];

    /// <summary>The same, with what their kits say. See <see cref="KitFiles.Load"/>.</summary>
    public IReadOnlyList<KitPlace> KitPlaces { get; internal set; } = [];

    /// <summary>Every kit that could be used.</summary>
    public IReadOnlyList<Kit> KnownKits { get; internal set; } = KitFiles.BuiltIn;

    /// <summary>Those that were added on the dashboard. They are watched and can be looked at, and have no actions.</summary>
    internal IReadOnlyList<KitPlace> AddedKits { get; set; } = [];

    public IReadOnlyList<KitPlace> AddedKitPlaces() => AddedKits;

    public IEnumerable<KitPlace> AllKitPlaces() => KitPlaces.Concat(AddedKits);

    /// <summary>Where this Quibbon waits for others that know its id: its hub, servers of this hub, and the PCs in <see cref="Devices"/>. The
    /// port is only open when one of them is expected.</summary>
    public int Port { get; set; } = Peer.DefaultPort;

    /// <summary>The PCs that may open the dashboard over the network, with the viewer.</summary>
    public List<DeviceSettings> Devices { get; set; } = [];

    /// <summary>The address under which phones open the dashboard.</summary>
    public PhoneAccess Phone { get; set; } = new();

    /// <summary>The phones that may open it. <c>quibbon add-phone</c> writes them.</summary>
    public List<PhoneSettings> Phones { get; set; } = [];

    /// <summary>The address under which the people of clients see their servers. Only on a hub.</summary>
    public ClientAccess ClientAccess { get; set; } = new();

    /// <summary>The addresses that are open for people over a network.</summary>
    internal IEnumerable<EntranceAccess> Entrances => new EntranceAccess[] { Phone, ClientAccess }.Where(e => e.Enabled);

    /// <summary>Set on the one server whose dashboard shows all the others.</summary>
    public HubSettings Hub { get; set; } = new();

    /// <summary>Set on every other server, to connect it to the hub.</summary>
    public FleetSettings Fleet { get; set; } = new();
}

public sealed class DeviceSettings
{
    public string Name { get; set; } = "";

    /// <summary>The id that the viewer on the PC shows.</summary>
    public string Id { get; set; } = "";
}

/// <summary>An https address of its own under which some people open the dashboard over a network.</summary>
public abstract class EntranceAccess
{
    /// <summary>With a name and not a number, such as <c>https://sre.example.com:5443</c>, because passkeys belong to a name. Empty: there is no such
    /// address.</summary>
    public string Url { get; set; } = "";

    /// <summary>The certificate for that name with those above it, as a PEM file. It is read again when it changes.</summary>
    public string Certificate { get; set; } = "";

    /// <summary>Its private key, as a PEM file that the service may read.</summary>
    public string Key { get; set; } = "";

    public bool Enabled => Url.Length > 0;

    /// <summary>Only this server reaches it, and a web server passes the callers on. Null: they come to Quibbon directly.</summary>
    public virtual int? LocalPort => null;

    /// <summary>The port that Quibbon listens on.</summary>
    public int Port => LocalPort ?? (Uri.TryCreate(Url, UriKind.Absolute, out var url) ? url.Port : 0);
}

public sealed class PhoneAccess : EntranceAccess
{
    /// <summary>Whether phones may come from the internet. Otherwise only from the network of this server, whatever the firewall lets through.</summary>
    public bool Public { get; set; }
}

/// <summary>The address on the hub where the people of clients sign in, from everywhere.</summary>
public sealed class ClientAccess : EntranceAccess
{
    /// <summary>For a server where a web server has the port of <see cref="EntranceAccess.Url"/>, because there are websites too. It passes the connections for this name on to
    /// this port, still encrypted and with the PROXY protocol, which says who the caller is. 0: Quibbon has the port itself.</summary>
    public int BehindPort { get; set; }

    /// <summary>Whom the people of a client ask when their access has ended, such as an e-mail address. Empty: the page names nobody.</summary>
    public string Contact { get; set; } = "";

    /// <summary>Where the owners of servers with <c>fleet.access</c> <c>owner</c> sign. It is a page apart from this hub, and the settings of these servers name the same one.</summary>
    public string ApprovalPage { get; set; } = "https://approve.quibbon.com";

    public override int? LocalPort => BehindPort == 0 ? null : BehindPort;
}

public sealed class PhoneSettings
{
    public string Name { get; set; } = "";

    /// <summary>The SHA-256 hash of the code in its QR code.</summary>
    public string Code { get; set; } = "";

    /// <summary>When the code ends. A phone that was added by then stays.</summary>
    public DateTimeOffset Until { get; set; }

    /// <summary>The id of the account whose role counts for this phone. Without one, it may do everything that phones can.</summary>
    public string Account { get; set; } = "";
}

public sealed class HubSettings
{
    public bool Enabled { get; set; }

    /// <summary>Whether servers may call the hub. Without it the hub only calls servers itself, and needs no open port for them.</summary>
    public bool AcceptCalls { get; set; }

    /// <summary>
    /// For a hub on which customers look after their servers themselves. The people who run it see only that a server is there. They may look into it while an owner of the
    /// customer allows it, and never change anything. Such a hub has no other servers than those that customers add, and itself.
    /// </summary>
    public bool ForCustomers { get; set; }

    /// <summary>How many answers the LLM of the hub gives each server without one of its own per hour, so that no server can run up a bill.</summary>
    public int MaxAnswersPerHour { get; set; } = 120;

    /// <summary>How the use of the LLM is counted for the monthly amount of a client.</summary>
    public AiCounting AiCounting { get; set; } = new();

    /// <summary>The model for clients with an API key of their own. Empty: the one in <c>llm.model</c> when the hub uses the API of Anthropic too, or else <see cref="LlmSettings.UsualClaude"/>.</summary>
    public string ClientKeyModel { get; set; } = "";

    /// <summary>Whether the hub visits the websites of its servers, to find out whether they work for visitors.</summary>
    public bool CheckWebsites { get; set; } = true;

    /// <summary>How long a server may be away before you are told.</summary>
    public double OfflineMinutes { get; set; } = 3;
}

/// <summary>
/// What one token of each kind counts, because they do not cost the same. The defaults follow the prices of one model, Claude Haiku 5.5. With another
/// one, set them after its price list.
/// </summary>
public sealed class AiCounting
{
    public double Input { get; set; } = 1;
    public double Output { get; set; } = 5;
    public double CacheRead { get; set; } = 0.1;

    /// <summary>Written into a cache for five minutes.</summary>
    public double CacheWrite { get; set; } = 1.25;

    /// <summary>Written into a cache for an hour.</summary>
    public double CacheWriteLong { get; set; } = 2;

    /// <summary>A question with more tokens than this, cached ones included, counts <see cref="LongFactor"/> times, with its answer. 0: length does not matter.</summary>
    public long LongFrom { get; set; } = 100_000;
    public double LongFactor { get; set; } = 5;

    /// <returns>Counted tokens, rounded up.</returns>
    public long Count(Llm.TokenUse use)
    {
        var fresh = Math.Max(0, use.Input - use.CacheRead - use.CacheWritten - use.CacheWrittenLong);
        var sum = fresh * Input + use.CacheRead * CacheRead + use.CacheWritten * CacheWrite + use.CacheWrittenLong * CacheWriteLong + use.Output * Output;
        return (long)Math.Ceiling(Math.Round(LongFrom > 0 && use.Input > LongFrom ? sum * LongFactor : sum, 3));
    }
}

public sealed class FleetSettings
{
    /// <summary>The id of the one hub that this server trusts. With an address in front, as in <c>hub.example.com:5089/id</c>, the server
    /// calls the hub. Without one it waits for the hub's call. Empty: this server has no hub.</summary>
    public string Hub { get; set; } = "";

    /// <summary><c>view</c>: the hub sees this server and may run the read-only checks. <c>manage</c>: it may also ask, approve and propose
    /// actions, always within this server's harness. <c>owner</c>: it may pass on what one of the <see cref="Owners"/> signed with a passkey, which
    /// this server checks itself. Without a signature, it can only look, ask the AI and leave notes for it.</summary>
    public string Access { get; set; } = "view";

    /// <summary>With <c>owner</c>: whose signature counts, each as the line that the approval page shows (<c>name=id.key</c>).</summary>
    public List<string> Owners { get; set; } = [];

    /// <summary>The same for people who may only approve and decline fixes, block or unblock an address, and take changes back.</summary>
    public List<string> Approvers { get; set; } = [];

    /// <summary>The lowest number of a signed list of people that this server takes. The approval page writes it into the command, so that a hub cannot begin with an old list
    /// on which somebody still is who was removed.</summary>
    public int FirstList { get; set; }

    /// <summary>The only page where a signature for this server may be made. Its host must not be the one of the hub. The passkeys are those of the domain above it.</summary>
    public string ApprovalPage { get; set; } = "https://approve.quibbon.com";

    public bool NeedsOwner => Access == "owner";

    /// <summary>How long the hub may be away before this server tells you, if it has alerts of its own. 0: it never does.</summary>
    public double HubAwayMinutes { get; set; } = 10;

    public bool Enabled => Hub.Length > 0;
}

public sealed class DashboardSettings
{
    public string Url { get; set; } = "http://127.0.0.1:5088";

    /// <summary>Set when a reverse proxy in front of a non-loopback address provides HTTPS. Without it such an address is refused.</summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>The names under which a reverse proxy passes requests on, such as <c>care.example.com</c>. It refuses other names with a dot.</summary>
    public List<string> Hosts { get; set; } = [];
}

public sealed class MonitorSettings
{
    public int IntervalSeconds { get; set; } = 15;

    /// <summary>Services of the operating system, and containers as <c>docker:name</c>.</summary>
    public List<string> Services { get; set; } = [];
    public List<WebsiteSettings> Websites { get; set; } = [];

    /// <summary>Whether what is watched can also be changed on the dashboard. For the modes of the actions, see <see cref="HarnessSettings.ChangeOnDashboard"/>.</summary>
    public bool ChangeOnDashboard { get; set; } = true;

    /// <summary>Whether you are told when something new runs here that is not watched.</summary>
    public bool TellNew { get; set; } = true;

    public ChangesSettings Changes { get; set; } = new();
    public HistorySettings History { get; set; } = new();

    /// <summary>What this file names, once the choices of the dashboard are in <see cref="Services"/> and <see cref="Websites"/> too.</summary>
    internal WatchedInFile? InFile { get; set; }
    internal IReadOnlySet<string> AddedServices { get; set; } = new HashSet<string>();
    internal IReadOnlySet<string> AddedWebsites { get; set; } = new HashSet<string>();

    /// <summary>Whether the dashboard added it. The settings file does not name it.</summary>
    public bool IsAddedService(string name) => AddedServices.Contains(name);

    public bool IsAddedWebsite(string name) => AddedWebsites.Contains(name);

    /// <summary>Those that are watched, and those of this file that are not wanted.</summary>
    public IEnumerable<WebsiteSettings> KnownWebsites() => Websites.Concat(InFile?.Websites ?? []);

    /// <summary>The same.</summary>
    public IEnumerable<string> KnownServices() => Services.Concat(InFile?.Services ?? []);

    public IEnumerable<BackupSettings> KnownBackups() => Backups.Concat(InFile?.Backups ?? []);

    internal IReadOnlyList<DiskSettings> ChosenDisks { get; set; } = [];
    internal IReadOnlySet<string> CertificatesOff { get; set; } = new HashSet<string>();
    internal IReadOnlyList<WebsiteSettings> AddedCertificates { get; set; } = [];
    internal IReadOnlyList<string> AddedWatches { get; set; } = [];

    /// <summary>Whether the limits of this disk were chosen on the dashboard.</summary>
    public bool IsChosenDisk(string disk) => ChosenDisks.Any(d => d.Is(disk));

    /// <summary>Whether the dashboard added what this watch looks at.</summary>
    public bool IsAddedWatch(string id) => id == JobWatch.Name || AddedWatches.Any(w => id == w || id.StartsWith(w + ":", StringComparison.Ordinal));

    /// <summary>What has a certificate that is watched: the websites with https, and what was added.</summary>
    public IEnumerable<WebsiteSettings> CertificateSites() => Websites.Where(w => IsSecure(w) && !CertificatesOff.Contains(w.Name)).Concat(AddedCertificates);

    /// <summary>Websites whose certificate is not wanted.</summary>
    public IEnumerable<WebsiteSettings> CertificatesNotWatched() => Websites.Where(w => IsSecure(w) && CertificatesOff.Contains(w.Name));

    private static bool IsSecure(WebsiteSettings site) => site.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public ThresholdSettings Cpu { get; set; } = new() { Percent = 95, Minutes = 15 };
    public ThresholdSettings Memory { get; set; } = new() { Percent = 90, Minutes = 10 };

    /// <summary>For every disk that is not in <see cref="Disks"/>.</summary>
    public ThresholdSettings Disk { get; set; } = new() { Percent = 90, Minutes = 0 };

    /// <summary>The disks that need limits of their own.</summary>
    public List<DiskSettings> Disks { get; set; } = [];

    /// <summary>The folders in which backup jobs leave their files.</summary>
    public List<BackupSettings> Backups { get; set; } = [];
    public CertificateSettings Certificates { get; set; } = new();
    public SystemSettings System { get; set; } = new();
    public SecuritySettings Security { get; set; } = new();
    public HardeningSettings Hardening { get; set; } = new();
    public ContainerSettings Containers { get; set; } = new();
    public WebErrorSettings WebErrors { get; set; } = new();
    public SqlServerSettings SqlServer { get; set; } = new();

    /// <summary>Test the configuration of the web servers in <see cref="Services"/> from time to time.</summary>
    public bool WebConfiguration { get; set; } = true;

    /// <summary>Numbers that applications publish about themselves.</summary>
    public List<ValueSettings> Values { get; set; } = [];
}

/// <summary>Every instance of SQL Server that is installed on this Windows. 0 turns a limit off.</summary>
public sealed class SqlServerSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>How old the last full or differential backup of a database may be.</summary>
    public double BackupHours { get; set; } = 48;

    /// <summary>The same for its log, when the recovery model needs that.</summary>
    public double LogBackupHours { get; set; } = 24;

    /// <summary>How long a query may wait for a lock of another one.</summary>
    public int BlockedSeconds { get; set; } = 120;

    /// <summary>Databases that may be offline or without a backup.</summary>
    public List<string> IgnoreDatabases { get; set; } = [];
}

/// <summary>The requests with a status of 500 or more, in every log of <c>diagnostics.logs</c> that is the access log of a web server.</summary>
public sealed class WebErrorSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>A problem when more than this part of the requests failed.</summary>
    public double Percent { get; set; } = 10;

    /// <summary>So few failures are never a problem, because on a quiet website one is already a large part.</summary>
    public int AtLeast { get; set; } = 10;

    /// <summary>How far to look back.</summary>
    public double Minutes { get; set; } = 5;
}

/// <summary>One number on a page, such as the status page of nginx, or values for Prometheus.</summary>
public sealed class ValueSettings
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>The line starts with this, and the number follows.</summary>
    public string Find { get; set; } = "";

    /// <summary>Optional: the start of the line with the whole. The value is then a percentage of it.</summary>
    public string Of { get; set; } = "";
    public string Unit { get; set; } = "";
    public double? Above { get; set; }
    public double? Below { get; set; }

    /// <summary>How long it must last.</summary>
    public double Minutes { get; set; } = 5;
}

/// <summary>One backup job. Quibbon looks at the names, sizes and dates of its files, and never at what is in them.</summary>
public sealed class BackupSettings
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";

    /// <summary>File name patterns, such as <c>shop-*.dump</c>. Each needs a fresh file. Empty: any file will do.</summary>
    public List<string> Files { get; set; } = [];

    /// <summary>Also look in the folders below.</summary>
    public bool Recursive { get; set; }

    /// <summary>The default suits a backup every night.</summary>
    public double MaxAgeHours { get; set; } = 26;
    public long MinKb { get; set; }

    /// <summary>A problem when the newest file is smaller than this part of the one before it. 0 turns that off.</summary>
    public double MinPercentOfPrevious { get; set; } = 50;

    /// <summary>Optional: the program that makes the backup, with its arguments, so that the action <c>run_backup</c> can start it.</summary>
    public List<string> Run { get; set; } = [];

    /// <summary>The account that runs it. Empty: root, or on Windows the system.</summary>
    public string RunAs { get; set; } = "";
    public int TimeoutMinutes { get; set; } = 60;

    /// <summary>Optional: restore the newest dump from time to time, to see whether it can be used.</summary>
    public RestoreTestSettings? Test { get; set; }
}

/// <summary>How to test the dump of a database. It needs Docker.</summary>
public sealed record RestoreTestSettings
{
    /// <summary>The name of a watched database in a container (<c>kits</c>). The test uses the same image.</summary>
    public string Database { get; set; } = "";

    /// <summary>Instead of <see cref="Database"/>: the kit, and an image that is on this server.</summary>
    public string Kit { get; set; } = "";
    public string Image { get; set; } = "";
    public double EveryDays { get; set; } = 7;

    /// <summary>A dump with fewer rows, in all tables together, is a problem.</summary>
    public long MinRows { get; set; } = 1;
    public int MemoryMb { get; set; } = 1024;
    public int TimeoutMinutes { get; set; } = 60;

    /// <summary>What a result belongs to.</summary>
    public override string ToString() => Database.Length > 0 ? Database : $"{Kit} {Image}";
}

/// <summary>What Quibbon remembers: what helped against a problem, and the notes of people.</summary>
public sealed class MemorySettings
{
    /// <summary>Where it is kept: <c>json</c>, a file in the data folder. <c>none</c>: nothing is remembered.</summary>
    public string Store { get; set; } = "json";
    public int MaxNotes { get; set; } = 50;

    /// <summary>How many of them the AI gets with every problem. It can search for the others.</summary>
    public int NotesAtStart { get; set; } = 5;

    /// <summary>How many problems. The one that was away for the longest time is forgotten first.</summary>
    public int MaxLessons { get; set; } = 200;

    /// <summary>Forget what helped against a problem that did not come back for so many days. 0: never. Notes always stay.</summary>
    public double KeepDays { get; set; }
}

/// <summary>The certificates of the websites in <see cref="MonitorSettings.Websites"/>.</summary>
public sealed class CertificateSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>A problem when one is valid for less than this.</summary>
    public double Days { get; set; } = 14;
}

/// <summary>What wears a Linux server down over time.</summary>
public sealed class SystemSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>How long a security update may wait. Many servers install them by themselves within a day.</summary>
    public double SecurityUpdateDays { get; set; } = 3;

    /// <summary>How long a server may run on although an update needs a reboot.</summary>
    public double RebootDays { get; set; } = 1;
    public bool FailedUnits { get; set; } = true;

    /// <summary>Units of systemd whose failure does not matter here.</summary>
    public List<string> IgnoreUnits { get; set; } = [];
    public double InodePercent { get; set; } = 90;
    public double SwapPercent { get; set; } = 80;
    public bool Clock { get; set; } = true;

    /// <summary>What the disks report about themselves. It needs smartctl, from the package smartmontools.</summary>
    public bool DiskHealth { get; set; } = true;
}

/// <summary>Keeps the measurements of the last weeks, one value for each hour, and warns before a disk is full.</summary>
public sealed class HistorySettings
{
    public bool Enabled { get; set; } = true;
    public int Days { get; set; } = 30;

    /// <summary>A problem when a disk will be full within so many days. 0: never.</summary>
    public double DiskFullDays { get; set; } = 7;
}

/// <summary>Remembers what changed on the server, for the AI and for the page "Changes".</summary>
public sealed class ChangesSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>More files with settings, or folders full of them. Quibbon only tells that a file changed, never what is in it.</summary>
    public List<string> Files { get; set; } = [];

    /// <summary>Files that change by themselves, such as <c>/etc/shop/cache/*</c>.</summary>
    public List<string> Ignore { get; set; } = [];
}

/// <summary>New accounts, administrators, SSH keys, open ports, and on Linux sudo rules.</summary>
public sealed class SecuritySettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Ports that may come and go.</summary>
    public List<int> IgnorePorts { get; set; } = [];
}

/// <summary>The test of how well this server is protected.</summary>
public sealed class HardeningSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Once a day at this time, in the time zone of the server.</summary>
    public string At { get; set; } = "03:30";
}

/// <summary>For the containers in <see cref="MonitorSettings.Services"/>. 0 turns a limit off.</summary>
public sealed class ContainerSettings
{
    public int RestartsPerHour { get; set; } = 3;

    /// <summary>Of the memory that the container may use, if it has a limit.</summary>
    public double MemoryPercent { get; set; } = 90;
    public int LogMb { get; set; } = 1024;

    /// <summary>How long a newer image may wait before Quibbon proposes the update. The first days show whether it has mistakes.</summary>
    public double ImageDays { get; set; } = 7;

    /// <summary>Containers whose images somebody else keeps up to date.</summary>
    public List<string> IgnoreImages { get; set; } = [];
}

/// <summary>One application, and where it runs.</summary>
public sealed class KitUse
{
    /// <summary>The name of a kit: one that comes with Quibbon, or a file in the folder <c>kits</c> next to the settings.</summary>
    public string Kit { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary><c>docker:</c> and the name of a container. Empty: on the server itself.</summary>
    public string In { get; set; } = "";

    /// <summary>The account that runs the programs of the kit. Empty: what the kit says.</summary>
    public string RunAs { get; set; } = "";

    /// <summary>Values for the options of the kit.</summary>
    public Dictionary<string, string> Options { get; set; } = [];

    /// <summary>Environment variables for the programs of the kit, such as a password. They do not show in the list of processes.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];

    /// <summary>Other limits for monitors of the kit, by their name.</summary>
    public Dictionary<string, double> Limits { get; set; } = [];

    /// <summary>Monitors, checks and actions of the kit that are not wanted here.</summary>
    public List<string> Off { get; set; } = [];
}

/// <summary>What is not set here comes from <see cref="MonitorSettings.Disk"/>.</summary>
public sealed class DiskSettings
{
    /// <summary>Where the disk is mounted, such as <c>/media/backup</c>, or <c>D:\</c>.</summary>
    public string Path { get; set; } = "";

    /// <summary>Whether its space is watched at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A problem when more than this is used.</summary>
    public double? Percent { get; set; }

    /// <summary>A problem when less than this is free, which suits large disks better. Alone, it replaces the percentage.</summary>
    public double? FreeGb { get; set; }

    public double? Minutes { get; set; }

    /// <summary>Whether it is also a problem when the disk is not there, such as a backup disk that is no longer mounted.</summary>
    public bool Required { get; set; }

    public bool Is(string disk) => string.Equals(Path.TrimEnd('/', '\\'), disk.TrimEnd('/', '\\'),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

public sealed class ThresholdSettings
{
    public bool Enabled { get; set; } = true;
    public double Percent { get; set; }

    /// <summary>How long the value must stay above the limit before it counts as a problem.</summary>
    public double Minutes { get; set; }
}

public sealed class WebsiteSettings
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public double DownMinutes { get; set; } = 1;

    /// <summary>Optional: a text that the page must contain, because a broken site often still answers.</summary>
    public string Contains { get; set; } = "";

    /// <summary>Optional: the only status that is right. Without it, every one below 500 is.</summary>
    public int Status { get; set; }

    /// <summary>Slower than this counts as slow. 0 turns the check off.</summary>
    public int SlowMs { get; set; }
    public double SlowMinutes { get; set; } = 5;

    /// <summary>Optional: the log in <c>diagnostics.logs</c> that explains problems of this website.</summary>
    public string Log { get; set; } = "";

    /// <summary>Optional: the service in <c>monitor.services</c> that serves this website.</summary>
    public string Service { get; set; } = "";

    /// <summary>Its name leads to a proxy or load balancer in front of this server. Otherwise another address means that the website is hosted elsewhere.</summary>
    public bool BehindProxy { get; set; }
}

public sealed class LlmSettings
{
    /// <summary>The model of Anthropic when nobody chose one.</summary>
    public const string UsualClaude = "claude-haiku-5-5";

    /// <summary>One of <c>openai</c> (any OpenAI-compatible URL, local or remote), <c>claude</c> (Anthropic API), <c>claude-cli</c>, <c>codex-cli</c>,
    /// <c>hub</c> (the LLM of the hub), <c>none</c>. Empty: <see cref="Settings.LlmProvider"/> decides.</summary>
    public string Provider { get; set; } = "";

    /// <summary>For <c>openai</c>. The default is a local Ollama.</summary>
    public string BaseUrl { get; set; } = "http://localhost:11434/v1";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";

    /// <summary>For the CLI providers: the program to run, when it is not on the PATH.</summary>
    public string CliPath { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>How many tokens the model can hold. Logs are shortened to fit. It does not change the model server, which has its own setting. 0: about 20,000 are used at most.</summary>
    public int ContextTokens { get; set; }

    /// <summary>How many answers the model may give in one investigation, including the final diagnosis.</summary>
    public int MaxSteps { get; set; } = 10;

    /// <summary>Investigations allowed per hour, so a flapping rule cannot run up a bill.</summary>
    public int MaxInvestigationsPerHour { get; set; } = 12;
}

public sealed class DiagnosticsSettings
{
    /// <summary>The only log files the LLM may read, by name. The path <c>docker:name</c> is the output of a container.</summary>
    public List<NamedPath> Logs { get; set; } = [];

    /// <summary>Those that were chosen on the dashboard to be searched for attacks. The settings file does not name them.</summary>
    internal IReadOnlySet<string> AddedLogs { get; set; } = new HashSet<string>();

    public bool IsAddedLog(string name) => AddedLogs.Contains(name);

    /// <summary>The only directories whose sizes the LLM may look at, by name.</summary>
    public List<NamedPath> Directories { get; set; } = [];
}

/// <summary>Looks for attacks in the SSH logins (on Windows: all failed logins) and in web server logs.</summary>
public sealed class AttackSettings
{
    /// <summary>Off by default, because a server may already have a program for this.</summary>
    public bool Enabled { get; set; }

    /// <summary>The logs of web servers, by their name in <c>diagnostics.logs</c>: access logs in the common or combined format, and error logs of nginx.</summary>
    public List<string> Logs { get; set; } = [];

    /// <summary>Failed logins from one address within a minute that count as guessing.</summary>
    public int LoginsPerMinute { get; set; } = 5;

    /// <summary>The same within a day, for slow guessing.</summary>
    public int LoginsPerDay { get; set; } = 50;

    /// <summary>Web requests from one address within 10 seconds that count as a flood.</summary>
    public int RequestsPerTenSeconds { get; set; } = 150;

    /// <summary>How many attacks you are told of per hour, the worst first. The others follow later if they go on.</summary>
    public int MaxPerHour { get; set; } = 4;
}

public sealed class NamedPath
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class HarnessSettings
{
    /// <summary>Validate, preview and audit actions, but change nothing. On until the operator turns it off.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>Per action name: <c>ask</c> (the default), <c>auto</c> or <c>off</c>.</summary>
    public Dictionary<string, string> Modes { get; set; } = [];

    /// <summary>Whether an administrator can choose the modes on the dashboard too. What is <c>off</c> here stays off.</summary>
    public bool ChangeOnDashboard { get; set; } = true;

    /// <summary>How many actions may run without a person's approval per hour. Further ones ask.</summary>
    public int MaxAutoPerHour { get; set; } = 3;

    public List<CleanupTarget> Cleanup { get; set; } = [];
    public FirewallSettings Firewall { get; set; } = new();
    public List<AppSetting> AppSettings { get; set; } = [];
    public List<CustomAction> Custom { get; set; } = [];
    public RebootSettings Reboot { get; set; } = new();
    public AnyCommandSettings AnyCommand { get; set; } = new();
}

/// <summary>When <c>reboot_server</c> may do it, in the time zone of the server.</summary>
public sealed class RebootSettings
{
    public string From { get; set; } = "03:00";
    public string To { get; set; } = "05:00";
}

/// <summary>A terminal on the dashboard of this server, for a person. The AI, a hub and a phone cannot use it.</summary>
public sealed class TerminalSettings
{
    public bool Enabled { get; set; }

    /// <summary>The account it opens. Never root: what needs its rights goes through <c>sudo</c>.</summary>
    public string Account { get; set; } = "";

    /// <summary>Whether it asks for the password of the account, so that somebody who got into the dashboard still has no shell.</summary>
    public bool AskPassword { get; set; } = true;

    /// <summary>It closes when nothing was typed for so long.</summary>
    public int IdleMinutes { get; set; } = 30;
}

/// <summary>Lets the LLM propose any command. A person has to approve the exact text of each one, whatever the modes say.</summary>
public sealed class AnyCommandSettings
{
    public bool Enabled { get; set; }

    /// <summary>The account that runs it. Empty: root, or on Windows the system.</summary>
    public string RunAs { get; set; } = "";

    /// <summary>Whether a hub may approve commands too. Whoever takes over the hub could then do anything here.</summary>
    public bool AllowFromHub { get; set; }
    public int TimeoutSeconds { get; set; } = 300;
}

public sealed class CleanupTarget
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";

    /// <summary>A file name pattern, such as <c>*.log.*</c>.</summary>
    public string Pattern { get; set; } = "";
    public double OlderThanDays { get; set; } = 7;
    public bool Recursive { get; set; }
}

public sealed class FirewallSettings
{
    public bool Enabled { get; set; }

    /// <summary>Addresses and ranges that are never blocked, on top of loopback and the private ranges.</summary>
    public List<string> NeverBlock { get; set; } = [];
    public int MaxBlockHours { get; set; } = 168;
}

/// <summary>One value in one configuration file that may be changed, and to what.</summary>
public sealed class AppSetting
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string File { get; set; } = "";

    /// <summary>For a JSON file: the path to the value, such as <c>Logging.LogLevel.Default</c>.</summary>
    public string JsonPath { get; set; } = "";

    /// <summary>For any other text file: a regular expression with a group named <c>value</c>. It must match exactly once.</summary>
    public string Match { get; set; } = "";

    /// <summary>A regular expression the whole new value must match.</summary>
    public string Allowed { get; set; } = "";
    public double? Min { get; set; }
    public double? Max { get; set; }

    /// <summary>Checks the changed configuration, for example <c>["nginx", "-t"]</c>. If it fails, the old file is put back.</summary>
    public List<string> Validate { get; set; } = [];

    /// <summary>A service to restart afterwards. It must be one of the monitored services.</summary>
    public string RestartService { get; set; } = "";
}

/// <summary>An action the operator adds: one fixed program with fixed arguments and, optionally, checked values in them.</summary>
public sealed class CustomAction
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>The program and its arguments. <c>{name}</c> inside an argument is replaced by that parameter. No shell is involved.</summary>
    public List<string> Command { get; set; } = [];
    public List<CustomParameter> Parameters { get; set; } = [];
    public int TimeoutSeconds { get; set; } = 120;
}

public sealed class CustomParameter
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>A regular expression the whole value must match.</summary>
    public string Allowed { get; set; } = "";
}

/// <summary>A task the LLM works on at fixed times. It uses tokens on every run.</summary>
public sealed class AutomationSettings
{
    public string Name { get; set; } = "";

    /// <summary><c>security</c> or <c>cleanup</c>: a routine that Quibbon knows. It collects the facts itself, so its report comes even without an LLM.</summary>
    public string Kind { get; set; } = "";

    /// <summary>What to look at, in plain words. A routine has its own, which this replaces.</summary>
    public string Task { get; set; } = "";

    /// <summary>Runs in this interval. Set either this or <see cref="At"/>.</summary>
    public int EveryMinutes { get; set; }

    /// <summary>Runs at this time of day, in the server's time zone, such as <c>03:00</c>.</summary>
    public string At { get; set; } = "";

    /// <summary>With <see cref="At"/>: only on these days, such as <c>Sunday</c>. Empty: every day.</summary>
    public List<string> Days { get; set; } = [];

    /// <summary>Lets actions whose mode is <c>auto</c> run without asking. Off: every action of this automation waits for approval.</summary>
    public bool MayAct { get; set; }

    /// <summary>Sends a message after every run, also when all is fine. Not set: yes with <see cref="At"/>, and no with <see cref="EveryMinutes"/>.</summary>
    public bool? Report { get; set; }

    public bool Reports => Report ?? At.Length > 0;
}

public sealed class UpdateSettings
{
    /// <summary>Asks Microsoft once a day whether the .NET inside Quibbon misses security fixes. Nothing about this server is sent.</summary>
    public bool Check { get; set; } = true;
}

/// <summary>Alerts by e-mail, through a mail server that you already use.</summary>
public sealed class EmailSettings
{
    public string Host { get; set; } = "";

    /// <summary>The connection starts plain and is then encrypted (STARTTLS), which is what port 587 expects.</summary>
    public int Port { get; set; } = 587;
    public bool Encrypted { get; set; } = true;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public List<string> To { get; set; } = [];
    public bool Enabled => Host.Length > 0;
}

/// <summary>A URL that gets every alert.</summary>
public sealed class WebhookSettings
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary><c>slack</c>, <c>discord</c> or <c>ntfy</c>. With <c>json</c> it gets the fields server, title, text, level and incident.</summary>
    public string Format { get; set; } = "json";

    /// <summary>Such as <c>Authorization</c>.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];
}

public sealed class TelegramSettings
{
    public string Token { get; set; } = "";
    public long ChatId { get; set; }

    /// <summary>The name of the account whose role counts in the chat. Without one, the chat may do everything.</summary>
    public string Account { get; set; } = "";
    public bool Enabled => Token.Length > 0;
}
