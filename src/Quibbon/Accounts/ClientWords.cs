using System.Globalization;
using System.Net.Mail;
using System.Text;
using Quibbon.Phones;

namespace Quibbon.Accounts;

public enum ClientNews { Offline, Back, WaitsForApproval, NeedsPerson, Closed, AiSoon, EndSoon, More, Test }

/// <summary>Something about one server for the people of its client.</summary>
/// <param name="Peer">The id of the key of the server, because another one may get its name.</param>
/// <param name="Title">Of the problem, as the server wrote it.</param>
public sealed record ClientMessage(ClientNews News, string Client, string Server, string Peer, string Title, string Incident, DateTimeOffset At)
{
    /// <summary>How much of the AI of this month is used.</summary>
    public int Percent { get; init; }

    /// <summary>When it begins again, or the last day with access, in UTC.</summary>
    public DateOnly Day { get; init; }

    /// <summary>With <see cref="ClientNews.WaitsForApproval"/>: whoever gets this may approve it.</summary>
    public bool IsForThem { get; init; }
}

/// <summary>
/// All words that the people of clients get in alerts, and nothing but these. Only those who may approve the fix are asked to. The page says it
/// in the same way, with <c>forClients</c>.
/// </summary>
internal static class ClientWords
{
    private const int MaxTitle = 150;

    /// <param name="Tag">A later notification with the same one replaces the one before.</param>
    public sealed record Words(string Title, string State, string Link, string Tag, bool IsGood);

    /// <param name="url">The address for clients.</param>
    public static Words Of(ClientMessage message, Uri url)
    {
        var (server, title) = (Text.OneLine(message.Server, 60), Text.OneLine(message.Title, MaxTitle).Trim());
        var page = $"{url.GetLeftPart(UriPartial.Authority)}/";
        var ofServer = $"{page}#{Uri.EscapeDataString(message.Server)}";
        Words Problem(string state, bool isGood = false) => new($"{server}: {title}", state, $"{ofServer}/problems/{Uri.EscapeDataString(message.Server)}/{Uri.EscapeDataString(message.Incident)}", $"{message.Server} {message.Incident}", isGood);
        return message.News switch
        {
            ClientNews.Offline => new Words($"{server} is offline", "It cannot be reached. The server or its network may be down.", ofServer, $"{message.Server} offline", false),
            ClientNews.Back => new Words($"{server} is back", "It can be reached again.", ofServer, $"{message.Server} offline", true),
            ClientNews.WaitsForApproval => Problem(message.IsForThem ? "A fix waits for your approval. Open the page to read what it does." : "Waiting for approval."),
            ClientNews.NeedsPerson => Problem("Needs a person."),
            ClientNews.Closed => Problem("This problem is closed.", isGood: true),
            ClientNews.AiSoon => new Words(string.Create(CultureInfo.InvariantCulture, $"{message.Percent}% of the AI for this month is used"), $"When all of it is used, problems are still found and shown, but no AI looks at them until {ClientAi.Day(message.Day)}.", $"{page}#fleet/people", "ai", false),
            ClientNews.EndSoon => new Words($"Your access lasts until {ClientAi.Day(message.Day)}", "After that day, this page shows no servers, and you get no alerts. If you want to keep it, ask the people who look after your servers.", $"{page}#fleet/people", "end", false),
            ClientNews.More => new Words("There is more on the page", "You got many alerts in the last hour. The page shows everything.", page, "more", false),
            _ => new Words("This is a test", "Alerts about your servers arrive here.", page, "test", true),
        };
    }

    public static MailMessage Mail(ClientMessage message, Uri url, string from, string to)
    {
        var words = Of(message, url);
        var mail = new MailMessage
        {
            From = new MailAddress(from), Subject = words.Title, SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8,
            Body = string.Create(CultureInfo.InvariantCulture, $"{words.Title}\n{words.State}\n{message.At.UtcDateTime:yyyy-MM-dd HH:mm} UTC\n\n{words.Link}\n\n-- \nTo switch these e-mails off, open \"Your account\" on that page.\n"),
        };
        mail.To.Add(new MailAddress(to));
        // So that nobody's out of office reply comes back.
        mail.Headers.Add("Auto-Submitted", "auto-generated");
        return mail;
    }

    /// <summary>The link for a first passkey, or for a new one after the old ones were lost.</summary>
    /// <param name="code">Works once. It is only in the link.</param>
    public static MailMessage Invitation(string name, string code, DateTimeOffset until, bool isNew, Uri url, string from, string to)
    {
        var page = url.GetLeftPart(UriPartial.Authority);
        var mail = new MailMessage
        {
            From = new MailAddress(from), Subject = isNew ? "Your access to your servers" : "A new link to sign in", SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8,
            Body = string.Create(CultureInfo.InvariantCulture, $"""
                Hello {name},

                {(isNew ? $"you can now see how your servers are at {page}." : $"you get a new passkey for {page}. The old ones do not work any more.")}
                Open this link on the device that you want to use. There you create a passkey, which signs you in with your face, finger or screen lock:

                {page}/#join/{code}

                The link works once, until {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Do not pass it on, because whoever opens it first gets your access.
                {page}/guide explains what a passkey is, and how to add another device.
                If you did not expect this, do not open it, and tell the people who look after your servers.

                """).ReplaceLineEndings("\n"),
        };
        mail.To.Add(new MailAddress(to));
        mail.Headers.Add("Auto-Submitted", "auto-generated");
        return mail;
    }

    /// <summary>For the notification of a browser. The screen lock shows it to everybody, so addresses are left out, as on the phones of the team.</summary>
    public static PhoneAlerts.PushText Push(ClientMessage message, Uri url)
    {
        var words = Of(message, url);
        return new PhoneAlerts.PushText(PhoneAlerts.WithoutAddresses(words.Title), string.Create(CultureInfo.InvariantCulture, $"{words.State} ({message.At.UtcDateTime:HH:mm} UTC)"), new Uri(words.Link).PathAndQuery + new Uri(words.Link).Fragment, words.Tag);
    }
}
