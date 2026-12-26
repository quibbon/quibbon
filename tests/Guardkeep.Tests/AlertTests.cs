using System.Net;
using System.Net.Sockets;
using System.Text;
using Guardkeep.Alerts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Guardkeep.Tests;

public class AlertTests
{
    private static readonly Alert Example = new("Port 8080 is open now", "By <nc> & @everyone", "problem", "ab12");

    private static WebhookSettings Hook(string format, string url = "https://example.com/hooks/x?wait=true") => new() { Name = "test", Url = url, Format = format };

    [Test]
    public void Every_receiver_gets_its_own_form()
    {
        Assert.That((string)WebhookAlerts.Compose(Hook("slack"), Example, "web1").Body["text"]!, Is.EqualTo("🔴 web1: Port 8080 is open now\nBy &lt;nc&gt; &amp; @everyone"));
        Assert.That(WebhookAlerts.Compose(Hook("discord"), Example, "web1").Body["allowed_mentions"]!["parse"]!.AsArray(), Is.Empty);
        Assert.That((string)WebhookAlerts.Compose(Hook("json"), Example, "web1").Body["level"]!, Is.EqualTo("problem"));
        var (url, body) = WebhookAlerts.Compose(Hook("ntfy", "https://ntfy.example.com/sub/my-topic"), Example, "web1");
        Assert.That((url.ToString(), (string)body["topic"]!, (int)body["priority"]!), Is.EqualTo(("https://ntfy.example.com/sub/", "my-topic", 5)));
    }

    [Test]
    public void An_announcement_says_how_bad_it_is()
    {
        Assert.That(Alert.Of("🔴 web1 has not been connected\nmore", quiet: false), Is.EqualTo(new Alert("web1 has not been connected", "web1 has not been connected\nmore", "problem", "")));
        Assert.That(Alert.Of("🟢 fine", quiet: false).Level, Is.EqualTo("ok"));
    }

    [Test]
    public void The_url_of_a_webhook_is_in_no_error()
    {
        using var http = WebhookAlerts.CreateClient();
        using var channel = new WebhookAlerts(Hook("json", "http://127.0.0.1:1/secret"), http, NullLogger<WebhookAlerts>.Instance);
        Assert.That(() => channel.SendAsync(Example, default), Throws.TypeOf<IOException>().With.Message.Not.Contains("secret").And.Message.Not.Contains("127.0.0.1"));
    }

    [Test]
    public async Task A_mail_server_gets_the_mail()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = ReceiveAsync(listener);
        using var channel = new EmailAlerts(new EmailSettings { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Encrypted = false, From = "guardkeep@example.com", To = ["me@example.com", "you@example.com"] }, NullLogger<EmailAlerts>.Instance);
        await channel.SendAsync(Example, default);

        Assert.That(await received, Does.Contain("RCPT TO:<you@example.com>").And.Contain("Port 8080 is open now").And.Contain("auto-generated"));
    }

    [Test]
    public void A_mail_server_without_encryption_gets_nothing()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = ReceiveAsync(listener);
        using var channel = new EmailAlerts(new EmailSettings { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, User = "me", Password = "hunter22", From = "a@example.com", To = ["b@example.com"] }, NullLogger<EmailAlerts>.Instance);
        Assert.That(() => channel.SendAsync(Example, default), Throws.TypeOf<IOException>().With.Message.Not.Contains("hunter22"));
    }

    private static async Task<string> ReceiveAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\r\n" };
        var all = new StringBuilder();
        await writer.WriteLineAsync("220 test");
        var isData = false;
        while (await reader.ReadLineAsync() is { } line)
        {
            all.AppendLine(line);
            if (isData && line != ".") continue;
            isData = line == "DATA";
            await writer.WriteLineAsync(isData ? "354 go on" : line == "QUIT" ? "221 bye" : "250 ok");
            if (line is "QUIT" or ".") break;
        }

        return all.ToString();
    }
}
