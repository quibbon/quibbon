using System.Net;
using System.Net.Mail;
using System.Runtime.CompilerServices;

namespace Quibbon.Alerts;

/// <summary>Hands one mail to the mail server of the settings.</summary>
internal static class MailPost
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    /// <param name="ownName">What this computer calls itself. Mail servers write it into the mail, where its reader can see it. Null: its real name.</param>
    /// <exception cref="IOException">It was not delivered. The message holds no secrets.</exception>
    public static async Task SendAsync(EmailSettings settings, MailMessage message, CancellationToken cancellation, string? ownName = null)
    {
        using var client = new SmtpClient(settings.Host, settings.Port) { EnableSsl = settings.Encrypted, UseDefaultCredentials = false };
        if (ownName is not null) OwnName(client) = ownName;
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

    /// <summary>.NET has no setting for it. A test tells when a later .NET names it differently.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_clientDomain")]
    private static extern ref string? OwnName(SmtpClient client);
}
