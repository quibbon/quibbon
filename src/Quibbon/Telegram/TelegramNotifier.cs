using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Telegram;

/// <summary>Writes incidents as Telegram messages. They are queued, so a slow Telegram never holds up an incident.</summary>
public sealed partial class TelegramNotifier : INotifier, IAnnouncer
{
    private const int MaxText = 3500;
    private const int MaxSteps = 4, MaxPreview = 1000;

    private readonly Channel<Outgoing> _queue = Channel.CreateBounded<Outgoing>(
        new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest });

    /// <param name="IsQuiet">For a report that all is fine, which may come at night.</param>
    public sealed record Outgoing(string Html, IReadOnlyList<Button> Buttons, string IncidentId, bool IsQuiet);

    public ChannelReader<Outgoing> Messages => _queue.Reader;

    public void Notify(Incident incident, string headline, bool askApproval) =>
        _queue.Writer.TryWrite(new Outgoing(Format(incident, headline, askApproval, out var shown), askApproval ? Buttons(incident, shown) : [], incident.Id, incident.IsQuiet));

    public void Announce(string text, bool quiet = false) => _queue.Writer.TryWrite(new Outgoing(Escape(text, MaxText), [], "", quiet));

    internal static string Format(Incident incident, string headline, bool askApproval) => Format(incident, headline, askApproval, out _);

    /// <param name="shown">The proposals that are in the text. Only these may have buttons.</param>
    private static string Format(Incident incident, string headline, bool askApproval, out List<Proposal> shown)
    {
        shown = [];
        var icon = incident.State == IncidentState.Resolved || incident.IsQuiet ? "🟢" : incident.Diagnosis?.Severity == "high" ? "🔴" : "🟠";
        var text = new StringBuilder($"{icon} <b>{Escape(incident.Title, 200)}</b>\n{Escape(headline, 800)}\n");
        if (headline.StartsWith("New problem", StringComparison.Ordinal)) text.Append($"\n{Escape(incident.Entries[0].Text, 800)}");
        if (askApproval || headline == "Report" || headline.StartsWith("Diagnosis", StringComparison.Ordinal))
        {
            if (incident.Diagnosis is { } diagnosis) 
            {
                text.Append($"\n{Marked(diagnosis.Summary, 1500)}\n");
                if (diagnosis.Steps.Count > 0) text.Append("\n<b>What to do</b>\n");
                foreach (var (step, i) in diagnosis.Steps.Take(MaxSteps).Select((s, i) => (s, i)))
                    text.Append(CultureInfo.InvariantCulture, $"{i + 1}. {Marked(step.Text, 200)}\n{(step.Command.Length is > 0 and <= 250 ? $"<code>{Escape(step.Command, 250)}</code>\n" : step.Command.Length > 0 ? "The command is on the dashboard.\n" : "")}");
                if (diagnosis.Steps.Count > MaxSteps) text.Append("The other steps are on the dashboard.\n");
            }

            if (incident.State == IncidentState.NeedsYou && incident.Diagnosis is null) text.Append($"\n{Escape(incident.Entries[^1].Text, 600)}\n");
            foreach (var proposal in Pending(incident))
            {
                var entry = $"\n<b>{shown.Count + 1}.</b> {Escape(proposal.Preview, MaxPreview)}\n<i>{Escape(proposal.Reason, 250)}</i>\n";
                if (text.Length + entry.Length > MaxText) break;
                text.Append(entry);
                shown.Add(proposal);
            }

            var more = incident.Proposals.Count(p => p.State == ProposalState.Pending) - shown.Count;
            if (more > 0) text.Append(CultureInfo.InvariantCulture, $"\n{more} more on the dashboard.");
            if (incident.Proposals.Any(p => p.State == ProposalState.Pending && !FitsIn(p))) text.Append("\nOne is too long to show here completely, so it can only be approved on the dashboard.");
        }

        return text.ToString();
    }

    private static List<Button> Buttons(Incident incident, List<Proposal> shown) => shown.SelectMany((p, i) => new[]
    {
        new Button($"✅ Run {i + 1}", $"a:{incident.Id}:{p.Id}"),
        new Button($"🚫 Decline {i + 1}", $"d:{incident.Id}:{p.Id}"),
    }).ToList();

    // Only as many as fit in one message: a button without its full description would ask for a blind approval.
    private static IEnumerable<Proposal> Pending(Incident incident) => incident.Proposals.Where(p => p.State == ProposalState.Pending && FitsIn(p)).Take(3);

    /// <summary>Of a command and of its values, every character counts. For the security updates, only the end of the list of packages is cut.</summary>
    private static bool FitsIn(Proposal proposal) => proposal.Action == InstallSecurityUpdatesAction.ActionName || proposal.Preview.Length <= MaxPreview;

    /// <summary>With the names between backticks as code. The pieces cannot be nested, because Telegram refuses a message with mistakes in its HTML.</summary>
    private static string Marked(string text, int max) => Code().Replace(Escape(text, max), "<code>$1</code>");

    [GeneratedRegex("`([^`\n]{1,200})`")]
    private static partial Regex Code();

    public static string Escape(string text, int max) => WebUtility.HtmlEncode(Text.Truncate(text, max));
}

/// <summary>Sends the queued messages and handles what the operator answers. Only the configured chat is obeyed.</summary>
public sealed class TelegramService(ITelegramApi telegram, TelegramNotifier notifier, TelegramSettings settings, Desks desks, ILogger<TelegramService> logger, AccountBook? accounts = null) : BackgroundService
{
    private readonly Dictionary<long, string> _incidentOfMessage = [];
    private readonly Lock _lock = new();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(SendAsync(stoppingToken), PollAsync(stoppingToken));

    private async Task SendAsync(CancellationToken cancellation)
    {
        await foreach (var (html, buttons, incident, quiet) in notifier.Messages.ReadAllAsync(cancellation))
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var message = await telegram.SendMessageAsync(settings.ChatId, html, buttons, cancellation, quiet);
                    if (incident.Length > 0)
                        lock (_lock) _incidentOfMessage[message] = incident;
                    break;
                }
                catch (TelegramException e)
                {
                    logger.LogWarning("Could not send to Telegram (attempt {Attempt}): {Error}", attempt, e.Message);
                    if (attempt == 5) break;
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt), cancellation);
                }
            }
        }
    }

    private async Task PollAsync(CancellationToken cancellation)
    {
        long offset = 0;
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                foreach (var update in await telegram.GetUpdatesAsync(offset, 30, cancellation))
                {
                    offset = update.Id + 1;
                    await HandleAsync(update, cancellation);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Telegram: {Error}", e.Message);
                await Task.Delay(TimeSpan.FromSeconds(10), cancellation);
            }
        }
    }

    internal async Task HandleAsync(Update update, CancellationToken cancellation)
    {
        if (update.Press is { } press && IsOurs(press.FromId, press.ChatId))
        {
            var parts = (press.Data ?? "").Split(':');
            if (parts.Length != 3) return;
            var desk = desks.Of(parts[1]);
            var action = desks.Find(parts[1])?.Proposals.FirstOrDefault(p => p.Id == parts[2])?.Action ?? "";
            var needed = parts[0] == "a" ? Rights.ForApproving(action) : Role.Operator;
            if (Now() is not var (role, by) || !role.Covers(needed))
            {
                await telegram.AnswerPressAsync(press.Id, "Not allowed", cancellation);
                await RefuseAsync(needed, cancellation);
                return;
            }

            await telegram.AnswerPressAsync(press.Id, parts[0] == "a" ? "Running…" : "Declined", cancellation);
            var done = parts[0] == "a" ? await desk.ApproveAsync(parts[1], parts[2], by, cancellation) is not null : parts[0] == "d" && desk.Decline(parts[1], parts[2], by);
            // The result of an action arrives as a notification of its own.
            if (!done) await SayAsync("That proposal is not waiting any more.", cancellation);
        }
        else if (update.Message is { Text: { Length: > 0 } text } message && IsOurs(message.FromId, message.ChatId))
        {
            string? incident = null;
            if (message.ReplyToMessageId is { } replied)
                lock (_lock) incident = _incidentOfMessage.GetValueOrDefault(replied);

            if (text is "/start" or "/help") await SayAsync("Reply to an alert to ask about it or to give a hint, or just write what is wrong. Buttons run or decline a proposal. /status shows open incidents.", cancellation);
            else if (Now() is not { } who) await RefuseAsync(Role.Viewer, cancellation);
            else if (text == "/status")
            {
                var open = desks.All.SelectMany(d => d.Store.All).Where(i => i.State is not (IncidentState.Resolved or IncidentState.Answered)).Select(i => $"• {TelegramNotifier.Escape(i.Title, 100)}: {i.State}").Take(20).ToList();
                await SayAsync(open.Count == 0 ? "Everything is fine." : string.Join('\n', open), cancellation);
            }
            else if (!who.Role.Covers(Role.Operator)) await RefuseAsync(Role.Operator, cancellation);
            else if (incident is not null) await SayAsync(desks.Of(incident).Say(incident, text) ? "Looking into it…" : "This incident is still being investigated. Try again when the diagnosis is here.", cancellation);
            else
            {
                desks.Ask(text);
                await SayAsync("Looking into it…", cancellation);
            }
        }
    }

    /// <summary>What the chat may do now, and its name for the audit log. Null when its account is gone, or belongs to a client, because the chat is about all servers.</summary>
    private (Role Role, string By)? Now() => settings.Account.Length == 0 ? (Role.Administrator, "Telegram") : accounts?.FindByName(settings.Account) is { Client.Length: 0 } account ? (account.Role, $"{account.Name} (Telegram)") : null;

    private Task RefuseAsync(Role needed, CancellationToken cancellation) =>
        SayAsync(Now() is null ? "This chat belongs to an account that does not exist on the dashboard, or to one of a client, so it can only receive messages. See telegram.account in the settings." : Rights.Refusal(needed), cancellation);

    private bool IsOurs(long from, long chat) => from == settings.ChatId && chat == settings.ChatId;

    private Task SayAsync(string html, CancellationToken cancellation) => telegram.SendMessageAsync(settings.ChatId, html, null, cancellation);
}
