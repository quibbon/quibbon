using System.Text;
using System.Text.Json.Nodes;

namespace Guardkeep.Alerts;

/// <summary>Posts alerts to a URL, in the form that the receiver understands.</summary>
public sealed class WebhookAlerts(WebhookSettings settings, HttpClient http, ILogger<WebhookAlerts> logger) : AlertChannel($"the webhook {settings.Name}", logger)
{
    // It never follows a redirect, which could take the headers with their secrets to somebody else.
    public static HttpClient CreateClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = TimeSpan.FromSeconds(20) };

    public override async Task SendAsync(Alert alert, CancellationToken cancellation)
    {
        var (url, body) = Compose(settings, alert, Environment.MachineName);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        foreach (var (name, value) in settings.Headers) request.Headers.TryAddWithoutValidation(name, value);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            // The URL itself is often the secret, so no message names it.
            if (!response.IsSuccessStatusCode) throw new IOException($"The receiver answered with status {(int)response.StatusCode}.");
        }
        catch (HttpRequestException e)
        {
            throw new IOException($"The receiver cannot be reached: {e.HttpRequestError}.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("The receiver did not answer in time.");
        }
    }

    internal static (Uri Url, JsonObject Body) Compose(WebhookSettings settings, Alert alert, string server)
    {
        var url = new Uri(settings.Url);
        var icon = alert.Level switch { "ok" => "🟢", "problem" => "🔴", _ => "🟠" };
        var plain = $"{server}: {alert.Title}\n{alert.Text}";
        switch (settings.Format)
        {
            case "slack":
                // The three characters with which Slack would make links and mentions.
                return (url, new JsonObject { ["text"] = $"{icon} {plain.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal)}" });
            case "discord":
                return (url, new JsonObject { ["content"] = Text.Truncate($"{icon} {plain}", 1900), ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() } });
            case "ntfy":
                // As JSON it goes to the server itself, and names the topic.
                var slash = url.AbsolutePath.LastIndexOf('/');
                return (new Uri(url, url.AbsolutePath[..(slash + 1)]), new JsonObject
                {
                    ["topic"] = Uri.UnescapeDataString(url.AbsolutePath[(slash + 1)..]), ["title"] = $"{icon} {server}: {alert.Title}", ["message"] = alert.Text, ["priority"] = alert.Level switch { "ok" => 2, "problem" => 5, _ => 4 },
                });
            default:
                return (url, new JsonObject { ["server"] = server, ["title"] = alert.Title, ["text"] = alert.Text, ["level"] = alert.Level, ["incident"] = alert.Incident });
        }
    }
}
