using System.Net;
using System.Net.Mail;
using System.Text;

namespace Guardkeep.Alerts;

public sealed class EmailAlerts(EmailSettings settings, ILogger<EmailAlerts> logger) : AlertChannel("e-mail", logger)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    public override async Task SendAsync(Alert alert, CancellationToken cancellation)
    {
        using var message = Compose(settings, alert, Environment.MachineName);
        using var client = new SmtpClient(settings.Host, settings.Port) { EnableSsl = settings.Encrypted, UseDefaultCredentials = false };
        if (settings.User.Length > 0) client.Credentials = new NetworkCredential(settings.User, settings.Password);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Patience);
        try
        {
            await client.SendMailAsync(message, limit.Token);
        }
        catch (SmtpException e)
        {
            throw new IOException($"{e.Message}{(e.InnerException is { } inner ? $" {inner.Message}" : "")}", e);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException($"{settings.Host} did not answer within {Patience.TotalSeconds:0} seconds.");
        }
    }

    internal static MailMessage Compose(EmailSettings settings, Alert alert, string server)
    {
        var message = new MailMessage
        {
            From = new MailAddress(settings.From),
            Subject = $"[{server}] {(alert.Level == "ok" ? "OK: " : "")}{alert.Title}",
            SubjectEncoding = Encoding.UTF8,
            Body = $"{alert.Text}\n\n-- \nGuardkeep on {server}\n",
            BodyEncoding = Encoding.UTF8,
        };
        foreach (var to in settings.To) message.To.Add(new MailAddress(to));
        // So that nobody's out of office reply comes back.
        message.Headers.Add("Auto-Submitted", "auto-generated");
        if (alert.Level == "problem") message.Priority = MailPriority.High;
        return message;
    }
}
