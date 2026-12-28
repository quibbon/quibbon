using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Quibbon.Platform;
using Quibbon.Telegram;

namespace Quibbon.Setup;

/// <summary>Asks the administrator in the terminal. What <paramref name="Hidden"/> reads is not shown. Both give null when there is nothing more to read.</summary>
public sealed record Terminal(Func<string, string?> Ask, Func<string, string?> Hidden, TextWriter Out)
{
    public static Terminal OfConsole => new(q => { Console.Write(q); return Console.ReadLine(); }, q => { Console.Write(q); return Console.IsInputRedirected ? Console.ReadLine() : ReadHidden(); }, Console.Out);

    private static string ReadHidden()
    {
        var text = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) text.Length = Math.Max(0, text.Length - 1);
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }

        Console.WriteLine();
        return text.ToString();
    }
}

/// <summary>
/// <c>quibbon set-claude</c> and <c>quibbon set-telegram</c>: ask for a token without showing it, and write what belongs to it into the settings and
/// the environment file, which only root can read. They write nothing before everything is known. The command then restarts the service and tries it.
/// </summary>
public static partial class ConnectCommand
{
    private const string ClaudeToken = "CLAUDE_CODE_OAUTH_TOKEN", ApiKey = "QUIBBON_LLM__APIKEY", TelegramToken = "QUIBBON_TELEGRAM__TOKEN";
    private const string Unchanged = "Nothing was changed.";

    /// <summary>Where the service finds programs. It cannot look into the home folders.</summary>
    internal static readonly string[] ProgramFolders = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin"];

    public static string EnvironmentFor(string settingsPath) => Path.ChangeExtension(Path.GetFullPath(settingsPath), ".env");

    public static int SetClaude(string settingsPath, Terminal terminal, IReadOnlyList<string> programFolders)
    {
        if (Read(settingsPath) is not { } settings) return Problem($"There are no settings that can be read at {settingsPath}.");
        terminal.Out.WriteLine("""
            Quibbon can use Claude in two ways. Either way, Claude gets parts of your logs when Quibbon looks for a cause.
              - With your subscription: install Claude Code on this server, run "claude setup-token" on any computer, and paste the token here.
              - With an API key of the Claude Console, which is paid by use. For a team, this is the better one, because a token belongs to one person.
            """);
        var secret = Clean(terminal.Hidden("The token or the API key (not shown): "), ClaudeToken, ApiKey, "ANTHROPIC_API_KEY");
        var isToken = secret.StartsWith("sk-ant-oat", StringComparison.Ordinal);
        if (!isToken && !secret.StartsWith("sk-ant-api", StringComparison.Ordinal) || !Secret().IsMatch(secret))
            return Problem($"That is neither a token of Claude Code, which begins with sk-ant-oat, nor an API key, which begins with sk-ant-api. {Unchanged}");

        var provider = isToken ? "claude-cli" : "claude";
        if (isToken && string.IsNullOrEmpty(SettingsText.Get(settings, "llm", "cliPath")) && !programFolders.Any(f => File.Exists(Path.Combine(f, "claude"))))
            return Problem($"With this token, Quibbon needs Claude Code on this server, in a folder for all accounts such as /usr/bin. Install it, then run this again. {Unchanged}");

        var usual = SettingsText.Get(settings, "llm", "provider") == provider && SettingsText.Get(settings, "llm", "model") is { Length: > 0 } now ? now : isToken ? "haiku" : "claude-haiku-5-5";
        var model = terminal.Ask($"Which model{(isToken ? ", such as haiku, sonnet or opus" : "")} [{usual}]: ")?.Trim() ?? "";
        if (model.Length == 0) model = usual;
        if (!Model().IsMatch(model)) return Problem($"That is not the name of a model. {Unchanged}");

        settings = SettingsText.Set(settings, "llm", "provider", JsonSerializer.Serialize(provider));
        settings = SettingsText.Set(settings, "llm", "model", JsonSerializer.Serialize(model));
        Save(settingsPath, settings, isToken ? ClaudeToken : ApiKey, secret);
        terminal.Out.WriteLine($"Saved. Quibbon uses {model}, {(isToken ? "through Claude Code" : "through the Claude API")}.");
        return 0;
    }

    /// <param name="wait">How long the person has to write to the bot.</param>
    public static async Task<int> SetTelegramAsync(string settingsPath, Terminal terminal, HttpClient http, TimeSpan wait, CancellationToken cancellation)
    {
        if (Read(settingsPath) is not { } settings) return Problem($"There are no settings that can be read at {settingsPath}.");
        terminal.Out.WriteLine("Every server needs a bot of its own. In Telegram, write /newbot to @BotFather, which gives you the token of a new one.");
        var token = Clean(terminal.Hidden("The token of the bot (not shown): "), TelegramToken);
        if (!BotToken().IsMatch(token)) return Problem($"That is not the token of a bot. It has a number, a colon and at least 30 more characters. {Unchanged}");

        var api = new TelegramApi(http, token);
        try
        {
            var bot = await api.NameAsync(cancellation);
            terminal.Out.WriteLine($"This is @{bot}. Open https://t.me/{bot} in Telegram, press Start and send it any message. Waiting up to {wait.TotalMinutes:0} minutes.");
            if (await FindChatAsync(api, terminal, wait, cancellation) is not { } chat) return Problem($"Nobody else wrote to the bot. {Unchanged}");
            await api.SendMessageAsync(chat, $"This is Quibbon on {WebUtility.HtmlEncode(Environment.MachineName)}. From now on, it writes to you here.", null, cancellation);

            settings = SettingsText.Set(settings, "telegram", "chatId", JsonSerializer.Serialize(chat));
            Save(settingsPath, settings, TelegramToken, token);
            terminal.Out.WriteLine("Saved. The bot sent you a test message.");
            return 0;
        }
        catch (TelegramException e)
        {
            var why = e.Message.Contains("(409)", StringComparison.Ordinal) ? " Another program uses this bot. If it is this Quibbon, the bot is set up already."
                : e.Message.Contains("(401)", StringComparison.Ordinal) || e.Message.Contains("(404)", StringComparison.Ordinal) ? " Is the token complete?" : "";
            return Problem($"{e.Message.TrimEnd('.')}.{why} {Unchanged}");
        }
    }

    /// <summary>Whoever is chosen here may approve actions, so the administrator confirms the name.</summary>
    private static async Task<long?> FindChatAsync(TelegramApi api, Terminal terminal, TimeSpan wait, CancellationToken cancellation)
    {
        var until = DateTimeOffset.UtcNow + wait;
        var refused = new HashSet<long>();
        long offset = 0;
        while (DateTimeOffset.UtcNow < until)
        {
            var (next, chats) = await api.PrivateChatsAsync(offset, timeoutSeconds: 10, cancellation);
            offset = next;
            foreach (var chat in chats.Where(c => !refused.Contains(c.Id)).DistinctBy(c => c.Id))
            {
                var answer = terminal.Ask($"{Text.OneLine(chat.Name, 100)} wrote to the bot. Is that you? This person may then approve actions. [y/N]: ")?.Trim().ToLowerInvariant();
                if (answer is "y" or "yes") return chat.Id;
                if (answer is null) return null;
                refused.Add(chat.Id);
            }
        }

        return null;
    }

    private static string? Read(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            _ = SettingsText.Get(text, "llm", "provider");
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The settings come last: with a new token and the old settings, the service still starts.</summary>
    private static void Save(string settingsPath, string settings, string name, string secret)
    {
        var file = EnvironmentFor(settingsPath);
        AtomicFile.Write(file, WithVariable(File.Exists(file) ? File.ReadAllText(file) : "", name, secret));
        AtomicFile.Write(settingsPath, settings);
    }

    internal static string WithVariable(string text, string name, string value) =>
        string.Concat(text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.TrimStart().StartsWith($"{name}=", StringComparison.Ordinal)).Append($"{name}={value}").Select(l => $"{l}\n"));

    /// <summary>Also takes a whole line of an environment file.</summary>
    private static string Clean(string? pasted, params string[] names)
    {
        var text = string.Concat((pasted ?? "").Where(c => !char.IsWhiteSpace(c)));
        foreach (var name in names)
            if (text.StartsWith($"{name}=", StringComparison.Ordinal)) text = text[(name.Length + 1)..];
        return text;
    }

    private static int Problem(string text)
    {
        Console.Error.WriteLine(text);
        return 1;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{30,500}\z")]
    private static partial Regex Secret();

    [GeneratedRegex(@"\A[0-9]{5,}:[A-Za-z0-9_-]{30,}\z")]
    private static partial Regex BotToken();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._\[\]-]{0,99}\z")]
    private static partial Regex Model();
}
