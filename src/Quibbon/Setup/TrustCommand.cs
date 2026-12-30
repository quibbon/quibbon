using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Net.Codecrete.QrCodeGenerator;
using Quibbon.Accounts;
using Quibbon.Owners;
using Quibbon.Phones;

namespace Quibbon.Setup;

/// <summary>
/// The commands that say whom this server trusts: its hub, and the PCs and phones that may open its dashboard. They write a small file next to the
/// settings, so that the settings keep their comments. Only an administrator can write there, so neither the hub nor the service can
/// change it.
/// </summary>
public static partial class TrustCommand
{
    private const string Fleet = "fleet", Devices = "devices", Phones = "phones";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string FileFor(string settingsPath) => Path.ChangeExtension(Path.GetFullPath(settingsPath), ".fleet.json");

    /// <param name="line">The id of the hub, with its address if this server is to call it.</param>
    /// <param name="owners">The lines of the approval page. With them, the hub can change nothing without the signature of one of these people. They replace those from before.</param>
    /// <param name="approvers">The same for people who may only approve fixes.</param>
    /// <param name="firstList">See <see cref="FleetSettings.FirstList"/>.</param>
    /// <param name="act">What an owner approves is really done from now on, and not only simulated as after a new installation.</param>
    public static int Join(string settingsPath, string line, bool manage, IReadOnlyList<string>? owners = null, IReadOnlyList<string>? approvers = null, string? firstList = null, bool act = false)
    {
        var first = 0;
        if (firstList is not null && (!int.TryParse(firstList, NumberStyles.None, CultureInfo.InvariantCulture, out first) || first < 1)) return Problem("--list needs the number that the approval page shows.");
        if ((firstList is not null || act) && owners is not { Count: > 0 }) return Problem("--list and --act only work together with --owner.");
        if (owners is { Count: > 0 } || approvers is { Count: > 0 }) return JoinWithOwners(settingsPath, line, manage, owners ?? [], approvers ?? [], first, act);
        if (Peer.Parse(line) is not { } hub) return Problem("This is not the line that the hub's dashboard shows. It ends with an id of 64 characters.");
        Change(settingsPath, file => file[Fleet] = new JsonObject { ["hub"] = hub.ToString(), ["access"] = manage ? "manage" : "view" });
        Console.WriteLine($"This server trusts the hub {hub.Id[..8]}…, which may {(manage ? "look, and ask for the actions in the settings of this server" : "only look")}.");
        return 0;
    }

    private static int JoinWithOwners(string settingsPath, string line, bool manage, IReadOnlyList<string> lines, IReadOnlyList<string> more, int firstList, bool act)
    {
        if (manage) return Problem("Use either --manage or --owner. With --manage, the hub needs no signature.");
        if (Peer.Parse(line) is not { } hub) return Problem("This is not the line that the hub's dashboard shows. It ends with an id of 64 characters.");
        if (lines.Count == 0) return Problem("A server needs at least one --owner. Somebody with --approver can only approve fixes.");
        var owners = lines.Select(OwnerKey.Parse).OfType<OwnerKey>().ToList();
        var approvers = more.Select(OwnerKey.Parse).OfType<OwnerKey>().ToList();
        List<OwnerKey> all = [.. owners, .. approvers];
        if (all.Count < lines.Count + more.Count) return Problem("This is not the line that the approval page shows for a passkey. It looks like anna=ID.KEY.");
        if (all.DistinctBy(o => o.Name).Count() < all.Count || all.DistinctBy(o => o.Id).Count() < all.Count) return Problem("Every passkey needs its own name, and can be given once.");
        // First this, because nothing is changed when the settings cannot be read.
        if (act && !Act(settingsPath)) return Problem($"{settingsPath} cannot be read, so nothing was changed. Try: quibbon edit");
        Change(settingsPath, file =>
        {
            var fleet = new JsonObject { ["hub"] = hub.ToString(), ["access"] = "owner", ["owners"] = Lines(owners) };
            if (approvers.Count > 0) fleet["approvers"] = Lines(approvers);
            if (firstList > 0) fleet["firstList"] = firstList;
            // Only there when somebody has an approval page of their own.
            if (file[Fleet]?["approvalPage"] is { } page) fleet["approvalPage"] = page.DeepClone();
            file[Fleet] = fleet;
        });
        Console.WriteLine($"This server trusts the hub {hub.Id[..8]}…, which may look. It changes something for it only with the passkey of: {string.Join(", ", owners.Select(o => o.Name))}.");
        if (approvers.Count > 0) Console.WriteLine($"These may only approve and decline fixes: {string.Join(", ", approvers.Select(o => o.Name))}.");
        Console.WriteLine(IsSimulating(settingsPath) ? "So far, this server only simulates what they approve. To change that, set dryRun to false with: quibbon edit"
            : "What they approve is really done on this server.");
        if (owners.Count == 1 && firstList == 0) Console.WriteLine("Whoever loses this only passkey has to run this command again. A second one, on another device, avoids that.");
        return 0;
    }

    private static bool Act(string settingsPath)
    {
        try
        {
            var text = File.ReadAllText(settingsPath);
            // Written into the file and not next to it, so that whoever looks there sees how it is.
            if (SettingsText.Get(text, "harness", "dryRun") is not { } now || !now.Equals("false", StringComparison.OrdinalIgnoreCase)) File.WriteAllText(settingsPath, SettingsText.Set(text, "harness", "dryRun", "false"));
            return true;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return false;
        }
    }

    private static bool IsSimulating(string settingsPath)
    {
        try
        {
            return !string.Equals(SettingsText.Get(File.ReadAllText(settingsPath), "harness", "dryRun"), "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return true;
        }
    }

    private static JsonArray Lines(IEnumerable<OwnerKey> keys) => new([.. keys.Select(o => (JsonNode)$"{o.Name}={o.Id}.{o.PublicKey}")]);

    /// <summary>Whether this server has joined a hub.</summary>
    public static bool HasHub(string settingsPath) => File.Exists(FileFor(settingsPath)) && JsonNode.Parse(File.ReadAllText(FileFor(settingsPath)))?[Fleet]?["hub"] is not null;

    public static int Leave(string settingsPath)
    {
        Change(settingsPath, file => file.Remove(Fleet));
        Console.WriteLine("This server trusts no hub.");
        return 0;
    }

    /// <param name="device">Name and id of the PC, as <c>name=id</c>.</param>
    public static int AddDevice(string settingsPath, string device)
    {
        var (name, id) = device.Split('=', 2) is [var first, var second] ? (first, Peer.Parse(second)) : (device, null);
        if (!Name().IsMatch(name)) return Problem("Give the PC a name of small letters, digits and dashes.");
        if (id is not { HasAddress: false }) return Problem("This is not the id that the viewer on the PC shows. It has 64 characters.");
        if (IsTaken(settingsPath, name) || Added(settingsPath, Devices).Any(d => (string?)d!["id"] == id.Id)) return Problem("There is already a PC or phone with this name or id. Remove it first.");
        Change(settingsPath, file => (file[Devices] ??= new JsonArray()).AsArray().Add((JsonNode)new JsonObject { ["name"] = name, ["id"] = id.Id }));
        Console.WriteLine($"The PC {name} may open the dashboard, which still asks to sign in.");
        return 0;
    }

    /// <summary>Takes back what a PC or a phone was allowed.</summary>
    public static int RemoveDevice(string settingsPath, string name)
    {
        var list = new[] { Devices, Phones }.FirstOrDefault(l => Added(settingsPath, l).Any(d => (string?)d!["name"] == name));
        if (list is null) return Problem($"There is no PC or phone with the name {name}.");
        Change(settingsPath, file => file[list]!.AsArray().RemoveAll(d => (string?)d!["name"] == name));
        Console.WriteLine($"{name} can no longer open the dashboard.");
        return 0;
    }

    private static readonly TimeSpan CodeLasts = TimeSpan.FromMinutes(10);

    /// <summary>Allows one more phone and shows its QR code. The file only gets the hash of the code.</summary>
    /// <param name="owner">The account whose role counts for it. Null: it may do everything that phones can.</param>
    public static int AddPhone(string settingsPath, Settings settings, string name, TimeProvider clock, TextWriter output, string? owner = null, AccountBook? accounts = null)
    {
        if (!settings.Phone.Enabled) return Problem("Phones cannot open this dashboard yet. Set phone.url, phone.certificate and phone.key in the settings first. install.md shows how.");
        if (!Name().IsMatch(name)) return Problem("Give the phone a name of small letters, digits and dashes.");
        if (IsTaken(settingsPath, name)) return Problem($"There is already a PC or phone with the name {name}. Remove it first, or choose another name.");
        Account? account = null;
        if (owner is not null && (account = accounts?.FindByName(owner)) is null) return Problem($"There is no account with the name {owner}. An administrator adds it on the dashboard, under People.");
        var code = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var added = new JsonObject { ["name"] = name, ["code"] = PhoneBook.HashOf(code), ["until"] = (clock.GetUtcNow() + CodeLasts).ToString("O") };
        // Only then, because older versions refuse a setting they do not know.
        if (account is not null) added["account"] = account.Id;
        Change(settingsPath, file => (file[Phones] ??= new JsonArray()).AsArray().Add((JsonNode)added));
        var link = $"{settings.Phone.Url.TrimEnd('/')}/#add/{code}";
        output.WriteLine($"Scan this with the phone {name}. It works once, for {CodeLasts.TotalMinutes:0} minutes. Whoever scans it can use the dashboard{(account is null ? "" : $" as {account.Name}, who is {AccountPages.Describe(account.Role)}")}, so show it to nobody{(account is null ? "" : " else")}.\n");
        Draw(QrCode.EncodeText(link, QrCode.Ecc.Low), output);
        output.WriteLine($"\nOr open this on the phone:\n\n  {link}\n");
        return 0;
    }

    /// <summary>Two rows of the code in each line. The colours are set, because a phone cannot read it light on dark.</summary>
    private static void Draw(QrCode code, TextWriter output)
    {
        const int Edge = 2;
        for (var y = -Edge; y < code.Size + Edge; y += 2)
        {
            var line = string.Concat(Enumerable.Range(-Edge, code.Size + (2 * Edge)).Select(x => (code.GetModule(x, y), code.GetModule(x, y + 1)) switch
            {
                (true, true) => '█',
                (true, false) => '▀',
                (false, true) => '▄',
                _ => ' ',
            }));
            output.WriteLine($"\e[30;107m{line}\e[0m");
        }
    }

    private static bool IsTaken(string settingsPath, string name) => new[] { Devices, Phones }.SelectMany(l => Added(settingsPath, l)).Any(d => (string?)d!["name"] == name);

    private static int Problem(string text)
    {
        Console.Error.WriteLine(text);
        return 2;
    }

    private static JsonArray Added(string settingsPath, string list) => Read(settingsPath)[list]?.AsArray() ?? [];

    private static JsonObject Read(string settingsPath) =>
        File.Exists(FileFor(settingsPath)) ? JsonNode.Parse(File.ReadAllText(FileFor(settingsPath)))?.AsObject() ?? [] : [];

    /// <summary>Writes into the file and does not replace it, so that its owner and access rights stay.</summary>
    private static void Change(string settingsPath, Action<JsonObject> change)
    {
        var file = Read(settingsPath);
        change(file);
        File.WriteAllText(FileFor(settingsPath), file.ToJsonString(Json) + "\n");
    }

    public const string HowToUseHubLlm = " To use the hub's LLM, set llm.provider to hub.";

    /// <summary>People must know where the log lines of this server go.</summary>
    private static void ShowLlm(Settings settings) => Console.WriteLine(settings.LlmProvider switch
    {
        "hub" => """
            LLM: this server uses the one of its hub. When something breaks, parts of the logs of this server go to the hub, and to the LLM that
            the hub uses. That can be an outside service. Secrets are masked first, but not every secret can be recognized. This server's
            dashboard shows which LLM it is. To use another one, or none, set llm.provider in the settings of this server.

            """,
        "none" => $"LLM: none, as the settings of this server say.{HowToUseHubLlm}\n",
        var own => $"LLM: this server keeps its own ({own}).{HowToUseHubLlm}\n",
    });

    /// <summary>Says what to paste elsewhere.</summary>
    public static void ShowId(Settings settings, string id)
    {
        var hub = Peer.Parse(settings.Fleet.Hub);
        if (hub is not null) ShowLlm(settings);
        if (hub is { HasAddress: true }) Console.WriteLine($"This server calls its hub. Paste this into the hub's dashboard:\n\n  {id}\n");
        var places = new List<string>();
        if (hub is { HasAddress: false }) places.Add("the hub's dashboard");
        if (settings.Devices.Count > 0) places.Add($"the viewer on your PC ({string.Join(", ", settings.Devices.Select(d => d.Name))})");
        if (places.Count == 0)
        {
            if (hub is null) Console.WriteLine($"The id of this Quibbon: {id}");
            return;
        }

        var addresses = Addresses();
        Console.WriteLine($"Paste this into {string.Join(" or ", places)}:\n");
        foreach (var address in addresses.DefaultIfEmpty("ADDRESS")) Console.WriteLine($"  {new Peer(address, settings.Port, id)}");
        Console.WriteLine();
        if (addresses.Count == 0) Console.WriteLine("Put the address of this server in place of ADDRESS.");
        else if (addresses.Count > 1) Console.WriteLine("Take the line with the address that can be reached from there. In a home network, that is the one whose beginning is the same.");
        Console.WriteLine($"This server waits on TCP port {settings.Port}. Quibbon changes no firewall for it, so open the port there if there is one.");
    }

    /// <summary>The public addresses, or else the ones in networks with a way out, which leaves out those of containers.</summary>
    private static List<string> Addresses()
    {
        var all = NetworkInterface.GetAllNetworkInterfaces().Where(i => i.OperationalStatus == OperationalStatus.Up && i.NetworkInterfaceType != NetworkInterfaceType.Loopback).Select(i => i.GetIPProperties())
            .Select(p => (HasGateway: p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)), Addresses: p.UnicastAddresses.Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList())).ToList();
        var open = all.SelectMany(i => i.Addresses).Where(IsPublic).ToList();
        return (open.Count > 0 ? open : all.Where(i => i.HasGateway).SelectMany(i => i.Addresses)).Select(a => a.ToString()).Distinct().ToList();
    }

    internal static bool IsPublic(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b[0] is not (0 or 10 or 127) && b[0] < 224 && !(b[0] == 100 && b[1] is >= 64 and < 128) && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and < 32) && !(b[0] == 192 && b[1] == 168);
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,40}\z")]
    private static partial Regex Name();
}
