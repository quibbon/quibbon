using System.Text.Json;
using System.Text.RegularExpressions;
using Quibbon.Alerts;
using Quibbon.Incidents;

namespace Quibbon.Phones;

/// <summary>
/// Alerts on the phones. The screen lock shows them to everybody, so they only say which server has what kind of problem. The rest is on
/// the dashboard, which asks for the passkey.
/// </summary>
public sealed partial class PhoneAlerts(PhoneBook book, WebPush push, string machine, ILogger<PhoneAlerts> logger) : AlertChannel("your phone", logger)
{
    public override async Task SendAsync(Alert alert, CancellationToken cancellation)
    {
        var text = JsonSerializer.Serialize(Compose(alert, machine), IncidentStore.Json);
        IOException? failed = null;
        var delivered = false;
        foreach (var (phone, address) in book.Receivers)
        {
            try
            {
                if (!await push.SendAsync(address, text, alert.Level != "ok", cancellation))
                {
                    logger.LogWarning("The phone {Phone} takes no messages any more. Switch them on again in the app", phone.Name);
                    book.SetPush(phone.Id, null);
                }

                delivered = true;
            }
            catch (IOException e)
            {
                failed = e;
            }
        }

        // Trying again would send it twice to those who have it.
        if (failed is not null && !delivered) throw failed;
        if (failed is not null) logger.LogWarning("An alert did not reach every phone: {Error}", failed.Message);
    }

    internal sealed record PushText(string Title, string Body, string Url, string Tag);

    internal static PushText Compose(Alert alert, string machine)
    {
        var title = Text.OneLine(WithoutAddresses(alert.Title), 120);
        var body = alert.Level switch { "ok" => "All fine.", "problem" => "This is serious. Open the app to see more.", _ => "Open the app to see more." };
        // What the hub announces about another server already begins with its name.
        return alert.Incident.Length > 0 ? new PushText($"{machine}: {title}", body, $"/#local/problems/local/{Uri.EscapeDataString(alert.Incident)}", alert.Incident) : new PushText(title, body, "/", "");
    }

    internal static string WithoutAddresses(string text) => Address().Replace(text, "an address");

    [GeneratedRegex(@"\b\d{1,3}(\.\d{1,3}){3}\b|(?<![\w:])(?=[0-9a-fA-F:]*:[0-9a-fA-F:]*:)[0-9a-fA-F:]{3,}(?![\w:])")]
    private static partial Regex Address();
}
