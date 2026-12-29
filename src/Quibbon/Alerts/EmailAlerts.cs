using System.Net.Mail;
using System.Text;

namespace Quibbon.Alerts;

public sealed class EmailAlerts(EmailSettings settings, ILogger<EmailAlerts> logger) : AlertChannel("e-mail", logger)
{
    public override async Task SendAsync(Alert alert, CancellationToken cancellation)
    {
        using var message = Compose(settings, alert, Environment.MachineName);
        await MailPost.SendAsync(settings, message, cancellation);
    }

    internal static MailMessage Compose(EmailSettings settings, Alert alert, string server)
    {
        var message = new MailMessage
        {
            From = new MailAddress(settings.From),
            Subject = $"[{server}] {(alert.Level == "ok" ? "OK: " : "")}{alert.Title}",
            SubjectEncoding = Encoding.UTF8,
            Body = $"{alert.Text}\n\n-- \nQuibbon on {server}\n",
            BodyEncoding = Encoding.UTF8,
        };
        foreach (var to in settings.To) message.To.Add(new MailAddress(to));
        // So that nobody's out of office reply comes back.
        message.Headers.Add("Auto-Submitted", "auto-generated");
        if (alert.Level == "problem") message.Priority = MailPriority.High;
        return message;
    }
}
