using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Guardkeep.Kits;
using Guardkeep.Metrics;
using Guardkeep.Platform;

namespace Guardkeep.Setup;

/// <summary><c>guardkeep --kits</c>: lists the kits, what is wrong with the files of an administrator, and what runs here that a kit could look after.</summary>
public static class KitCommand
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(string settingsPath, CancellationToken cancellation)
    {
        var folder = KitFiles.FolderFor(settingsPath);
        var (kits, problems) = KitFiles.Read(folder);
        foreach (var kit in kits)
        {
            Console.WriteLine($"{kit.Name}: {kit.Title}{(KitFiles.BuiltIn.Contains(kit) ? "" : ", your own")}");
            foreach (var monitor in kit.Monitors) Console.WriteLine($"  monitor {monitor.Name}: {monitor.Title}");
            foreach (var check in kit.Checks) Console.WriteLine($"  check   {KitParts.NameOf(kit, check.Name)}: {check.Description}");
            foreach (var action in kit.Actions) Console.WriteLine($"  action  {KitParts.NameOf(kit, action.Name)}: {action.Description}{(action.Risk == "low" ? "" : " (always asks)")}");
        }

        Console.WriteLine($"\nYour own kits belong into {folder}, one .json file for each. To use a kit, add it to \"kits\" in the settings.");
        await ProposeAsync(settingsPath, cancellation);
        foreach (var problem in problems) Console.Error.WriteLine(problem);
        return problems.Count == 0 ? 0 : 1;
    }

    private static async Task ProposeAsync(string settingsPath, CancellationToken cancellation)
    {
        using var dockerHttp = DockerClient.CreateClient();
        using var webHttp = WebsiteChecker.CreateClient();
        var notes = new List<string>();
        var found = await new ServerScan(new ProcessRunner(), new DockerClient(dockerHttp), new WebsiteChecker(webHttp)).KitsAsync(notes, cancellation);
        var used = Used(File.Exists(settingsPath) ? await File.ReadAllTextAsync(settingsPath, cancellation) : "{}");
        var missing = found.Where(k => !used.Contains((k.Kit, k.In, k.RunAs)) && !used.Contains((k.Kit, k.In, ""))).ToList();
        if (missing.Count > 0) Console.WriteLine($"\nThese run here, and the settings do not use a kit for them yet:\n{string.Join(",\n", missing.Select(k => "  " + Describe(k).ToJsonString(Json)))}");
        foreach (var note in notes) Console.WriteLine(note);
    }

    /// <summary>The kits in the settings, and where each is used.</summary>
    internal static HashSet<(string Kit, string In, string RunAs)> Used(string settings)
    {
        try
        {
            var root = JsonNode.Parse(settings, new JsonNodeOptions { PropertyNameCaseInsensitive = true }, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return (root?["kits"] as JsonArray ?? []).Select(k => (k?["kit"]?.ToString() ?? "", k?["in"]?.ToString() ?? "", k?["runAs"]?.ToString() ?? "")).ToHashSet();
        }
        catch (JsonException)
        {
            // "guardkeep check" says what is wrong with the settings.
            return [];
        }
    }

    /// <summary>As it is written in the settings.</summary>
    internal static JsonNode Describe(KitUse kit)
    {
        var use = new JsonObject { ["kit"] = kit.Kit, ["name"] = kit.Name };
        if (kit.In.Length > 0) use["in"] = kit.In;
        if (kit.RunAs.Length > 0) use["runAs"] = kit.RunAs;
        if (kit.Environment.Count > 0) use["environment"] = new JsonObject(kit.Environment.Select(e => KeyValuePair.Create(e.Key, (JsonNode?)JsonValue.Create(e.Value))));
        if (kit.Options.Count > 0) use["options"] = new JsonObject(kit.Options.Select(o => KeyValuePair.Create(o.Key, (JsonNode?)JsonValue.Create(o.Value))));
        return use;
    }
}
