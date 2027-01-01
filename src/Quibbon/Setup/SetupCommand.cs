using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quibbon.Incidents;
using Quibbon.Metrics;
using Quibbon.Platform;

namespace Quibbon.Setup;

/// <param name="Key">Goes into the environment file, not into the settings.</param>
public sealed record LlmChoice(string Provider, string BaseUrl = "", string Model = "", string Key = "");

/// <summary><c>quibbon --setup</c>: looks at the server and writes settings to start with, in dry run.</summary>
public static class SetupCommand
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Programs that watch for attacks themselves.</summary>
    internal static readonly string[] AttackGuards = ["homunculus-sec", "fail2ban", "crowdsec"];

    /// <param name="ask">Whether a person is there to answer.</param>
    public static async Task<int> RunAsync(string path, bool ask, CancellationToken cancellation)
    {
        path = Path.GetFullPath(path);
        if (File.Exists(path))
        {
            Console.Error.WriteLine($"{path} exists and stays as it is. To see what the setup would write today, give another path.");
            return 1;
        }

        Console.WriteLine("Looking at this server. Nothing is changed.");
        using var dockerHttp = DockerClient.CreateClient();
        using var webHttp = WebsiteChecker.CreateClient();
        var scan = await new ServerScan(new ProcessRunner(), new DockerClient(dockerHttp), new WebsiteChecker(webHttp)).RunAsync(cancellation);
        Print("Services and containers", scan.Services);
        Print("Also running, not added", scan.Others.Where(o => !o.IsOfSystem).Select(o => o.Name));
        Print("Websites", scan.Websites);
        Print("Not added, because they do not answer over HTTPS", scan.Silent);
        Print("Applications with a kit", scan.Kits.Select(k => $"{k.Name} ({k.Kit})"));
        Print("Logs", scan.Logs.Select(l => l.Path));
        foreach (var note in scan.Notes) Console.WriteLine($"Note: {note}");

        var llm = ask ? AskLlm(scan) : new LlmChoice("");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, Write(scan, llm), cancellation);
        Console.WriteLine($"\nWrote {path}. Actions are in dry run: Quibbon shows what it would do and changes nothing.");
        if (llm.Key.Length > 0) await KeepKeyAsync(Path.ChangeExtension(path, ".env"), llm.Key, cancellation);
        return 0;
    }

    private static void Print(string title, IEnumerable<string> items)
    {
        var list = items.ToList();
        if (list.Count > 0) Console.WriteLine($"{title}: {string.Join(", ", list)}");
    }

    private static LlmChoice AskLlm(ScanResult scan)
    {
        var choices = new List<(string Text, Func<LlmChoice> Choose)> { ("None here. Monitoring and alerts work without one, and if this server joins a hub, it uses the LLM of the hub.", () => new LlmChoice("")) };
        foreach (var model in scan.OllamaModels) choices.Add(($"{model}, local on this server. No log leaves the server.", () => new LlmChoice("openai", $"{ServerScan.OllamaUrl}/v1", model)));
        choices.Add(("Another OpenAI-compatible URL", () => new LlmChoice("openai", Ask("URL, up to /v1"), Ask("Model"), AskHidden("API key, or nothing"))));
        choices.Add(("The Claude API", () => new LlmChoice("claude", "", Ask("Model"), AskHidden("API key"))));

        Console.WriteLine("\nWhich LLM should look for the cause when something breaks? A remote one gets parts of your logs.");
        for (var i = 0; i < choices.Count; i++) Console.WriteLine($"  {i + 1}. {choices[i].Text}");
        while (true)
        {
            Console.Write("Number [1]: ");
            var answer = Console.ReadLine()?.Trim() ?? "";
            if (answer.Length == 0) return choices[0].Choose();
            if (int.TryParse(answer, out var number) && number >= 1 && number <= choices.Count) return choices[number - 1].Choose();
        }
    }

    private static string Ask(string question)
    {
        while (true)
        {
            Console.Write($"{question}: ");
            var line = Console.ReadLine() ?? throw new InvalidOperationException("The setup was stopped.");
            if (line.Trim() is { Length: > 0 } answer) return answer;
        }
    }

    private static string AskHidden(string question)
    {
        Console.Write($"{question} (not shown): ");
        var text = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) text.Length = Math.Max(0, text.Length - 1);
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }

        Console.WriteLine();
        return text.ToString().Trim();
    }

    private static async Task KeepKeyAsync(string file, string key, CancellationToken cancellation)
    {
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine("Windows keeps the key in the system environment. Set the variable QUIBBON_LLM__APIKEY there, for the whole machine.");
            return;
        }

        // Only root reads this file: systemd passes the values on to the service.
        await using var stream = new FileStream(file, new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"QUIBBON_LLM__APIKEY={key}\n"), cancellation);
        Console.WriteLine($"The key is in {file}, which only root can read.");
    }

    /// <summary>JSON with comments, because a person is going to read and change it.</summary>
    internal static string Write(ScanResult scan, LlmChoice llm)
    {
        var log = scan.WebServer is null ? null : scan.Logs.FirstOrDefault(l => l.Path == scan.WebServer)?.Name ?? scan.Logs.FirstOrDefault(l => l.Name.EndsWith("error", StringComparison.Ordinal))?.Name;
        var sites = scan.Websites.Select(host =>
        {
            var site = new JsonObject { ["name"] = host, ["url"] = $"https://{host}/", ["downMinutes"] = 1, ["slowMs"] = 5000 };
            if (log is not null) site["log"] = log;
            if (scan.WebServer is { } server && scan.Services.Contains(server)) site["service"] = server;
            return site;
        });

        var custom = new JsonArray();
        if (scan.Docker)
            custom.Add((JsonNode)new JsonObject { ["name"] = "prune_docker_images", ["description"] = "Frees disk space by deleting Docker images that have no name and that no container uses", ["command"] = Strings(["docker", "image", "prune", "--force"]) });
        if (!OperatingSystem.IsWindows())
            custom.Add((JsonNode)new JsonObject
            {
                ["name"] = "shrink_journal",
                ["description"] = "Frees disk space by shrinking the systemd journal to the given size in MB",
                ["command"] = Strings(["journalctl", "--vacuum-size={megabytes}M"]),
                ["parameters"] = new JsonArray(new JsonObject { ["name"] = "megabytes", ["description"] = "Size to keep", ["allowed"] = "[1-9][0-9]{2,3}" }),
            });

        var model = new JsonObject();
        if (llm.Provider.Length > 0) model["provider"] = llm.Provider;
        if (llm.BaseUrl.Length > 0) model["baseUrl"] = llm.BaseUrl;
        if (llm.Model.Length > 0) model["model"] = llm.Model;
        if (llm.BaseUrl.StartsWith(ServerScan.OllamaUrl, StringComparison.Ordinal)) model["timeoutSeconds"] = 900;

        var text = new StringBuilder("{\n  // Written by quibbon --setup from what runs on this server. Look through it and change what does not fit.\n  // Every name must be spelled as here: an unknown one stops Quibbon from starting.\n");
        Section("dashboard", "Only this server can open the dashboard. Use the viewer on your PC, an SSH tunnel or an HTTPS reverse proxy.", new JsonObject { ["url"] = "http://127.0.0.1:5088" });
        Section("monitor", "What is watched. docker: marks a container. Each of the services may also be restarted, once a person approves it.", new JsonObject
        {
            ["intervalSeconds"] = 15,
            ["services"] = Strings(scan.Services),
            ["websites"] = new JsonArray([.. sites]),
            ["cpu"] = new JsonObject { ["percent"] = 95, ["minutes"] = 15 },
            ["memory"] = new JsonObject { ["percent"] = 90, ["minutes"] = 10 },
            ["disk"] = new JsonObject { ["percent"] = 90 },
            ["backups"] = new JsonArray(),
        });
        Section("kits", "The applications that Quibbon looks after more closely, each with a kit: its monitors, checks and actions. \"sudo quibbon kits\" lists the kits. The folders of your backups belong above, into monitor.backups; install.md shows how.",
            new JsonArray([.. scan.Kits.Select(KitCommand.Describe)]));
        Section("llm", "provider: openai (any OpenAI-compatible URL, local or remote), claude, claude-cli, codex-cli, hub (the LLM of the hub) or none. Without it: hub, once this server has joined one. Keys do not belong in this file.", model);
        Section("diagnostics", "What the LLM may look at, besides the system log and the general state of the server.", new JsonObject
        {
            ["logs"] = Named(scan.Logs),
            ["directories"] = Named(scan.Directories),
        });
        Section("attacks", scan.Services.Intersect(AttackGuards).FirstOrDefault() is { } guard ? $"Off, because {guard} already does this here. With both, you would hear of every attack twice."
            : "Looks for password guessing, scanners and floods in the SSH logins and in these web server logs. Blocking an attacker asks you first.", new JsonObject
        {
            ["enabled"] = !scan.Services.Intersect(AttackGuards).Any(),
            ["logs"] = Strings(scan.Logs.Where(l => l.Name is "nginx-access" or "nginx-error" or "apache-access" or "httpd-access" || ServiceNames.IsContainer(l.Path) || Iis.IsLog(l.Path)).Select(l => l.Name)),
        });
        Section("harness", "What may be changed, once a person approves it. With dryRun, nothing is changed at all.", new JsonObject
        {
            ["dryRun"] = true,
            ["modes"] = new JsonObject(),
            ["cleanup"] = new JsonArray([.. scan.Cleanup.Select(c => new JsonObject { ["name"] = c.Name, ["path"] = c.Path, ["pattern"] = c.Pattern, ["olderThanDays"] = c.OlderThanDays, ["recursive"] = c.Recursive })]),
            ["firewall"] = new JsonObject { ["enabled"] = scan.Firewall, ["neverBlock"] = Strings(scan.OperatorAddress is { } address ? [address] : []), ["maxBlockHours"] = 168 },
            ["reboot"] = new JsonObject { ["from"] = "03:00", ["to"] = "05:00" },
            ["custom"] = custom,
        });
        Section("automations", "Routines at fixed times, in the time zone of this server, with a short report after each. Without an LLM, the report has only the numbers. Nothing is changed without your approval.", new JsonArray(
            new JsonObject { ["name"] = "Nightly security review", ["kind"] = Routine.Security, ["at"] = "03:00" },
            new JsonObject { ["name"] = "Weekly cleanup", ["kind"] = Routine.Cleanup, ["at"] = "04:00", ["days"] = Strings(["Sunday"]) }));
        Section("telegram", "Your chat id. The token of the bot does not belong in this file: it is QUIBBON_TELEGRAM__TOKEN in the environment.", new JsonObject { ["chatId"] = 0 }, last: true);
        return text.Append("}\n").ToString();

        void Section(string name, string comment, JsonNode value, bool last = false) =>
            text.Append($"\n  // {comment}\n  \"{name}\": {value.ToJsonString(Json).ReplaceLineEndings("\n  ")}{(last ? "" : ",")}\n");
        static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => JsonValue.Create(v))]);
        static JsonArray Named(IEnumerable<NamedPath> paths) => new([.. paths.Select(p => new JsonObject { ["name"] = p.Name, ["path"] = p.Path })]);
    }
}
