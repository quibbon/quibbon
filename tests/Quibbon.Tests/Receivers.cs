using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Quibbon.Phones;

namespace Quibbon.Tests;

/// <summary>A mail server in the test itself. Nothing leaves the computer.</summary>
internal sealed partial class MailReceiver : IAsyncDisposable
{
    /// <param name="Raw">Everything that was sent, also what is not part of the mail.</param>
    public sealed record Mail(string To, string Subject, string Body, string Raw);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _running;

    public MailReceiver()
    {
        _listener.Start();
        _running = RunAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public ConcurrentQueue<Mail> Mails { get; } = [];

    /// <summary>What it answers for a recipient. Null: it takes the mail.</summary>
    public Func<string, Task<string?>> Answer { get; set; } = _ => Task.FromResult<string?>(null);

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => TalkAsync(client));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException)
        {
            // The test is over.
        }
    }

    private async Task TalkAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 test");
            var (all, data, to) = (new StringBuilder(), new StringBuilder(), new List<string>());
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                all.AppendLine(line);
                var answer = "250 ok";
                if (line.StartsWith("RCPT TO:", StringComparison.Ordinal))
                {
                    var address = line["RCPT TO:<".Length..].TrimEnd('>');
                    if (await Answer(address) is { } refused) answer = refused;
                    else to.Add(address);
                }
                else if (line == "DATA")
                {
                    await writer.WriteLineAsync("354 go on");
                    while (await reader.ReadLineAsync(_stop.Token) is { } part && part != ".") data.AppendLine(part);
                    var raw = all.Append(data).ToString();
                    Mails.Enqueue(Read(string.Join(' ', to), data.ToString(), raw));
                }
                else if (line == "QUIT")
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }

                await writer.WriteLineAsync(answer);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // The other side went away.
        }
    }

    private static Mail Read(string to, string data, string raw)
    {
        var parts = data.ReplaceLineEndings("\n").Split("\n\n", 2);
        var head = Folded().Replace(parts[0], " ");
        var body = head.Contains("base64", StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[1].Replace("\n", "", StringComparison.Ordinal))) : Unquoted(parts[1].Replace("=\n", "", StringComparison.Ordinal));
        var subject = head.Split('\n').Single(l => l.StartsWith("Subject:", StringComparison.OrdinalIgnoreCase))["Subject:".Length..].Trim();
        subject = Between().Replace(subject, "?==?");
        subject = Encoded().Replace(subject, m => m.Groups[1].Value is "B" or "b" ? Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[2].Value)) : Unquoted(m.Groups[2].Value.Replace('_', ' ')));
        return new Mail(to, subject, body, raw);
    }

    private static string Unquoted(string text) => Quoted().Replace(text, m => Encoding.UTF8.GetString(Convert.FromHexString(m.Value.Replace("=", "", StringComparison.Ordinal))));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _running;
    }

    [GeneratedRegex(@"\n[ \t]+")]
    private static partial Regex Folded();

    [GeneratedRegex(@"\?=\s+=\?")]
    private static partial Regex Between();

    [GeneratedRegex(@"=\?utf-8\?([BbQq])\?([^?]*)\?=")]
    private static partial Regex Encoded();

    [GeneratedRegex(@"(=[0-9A-F]{2})+")]
    private static partial Regex Quoted();
}

/// <summary>The message service of a browser maker, and the browsers. It reads what arrives, as the browser would.</summary>
internal sealed class PushReceiver : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, (ECDiffieHellman Key, byte[] Point, byte[] Auth, string Of)> _browsers = [];

    public ConcurrentQueue<(string Of, string Text)> Texts { get; } = [];
    public ConcurrentQueue<string> Senders { get; } = [];
    public Func<string, Task<HttpStatusCode>> Answer { get; set; } = _ => Task.FromResult(HttpStatusCode.Created);

    public PushAddress Browser(string of)
    {
        var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        byte[] point = [4, .. q.X!, .. q.Y!];
        var auth = RandomNumberGenerator.GetBytes(16);
        var endpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}";
        _browsers[endpoint] = (key, point, auth, of);
        return new PushAddress(endpoint, Base64Url.EncodeToString(point), Base64Url.EncodeToString(auth));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var (key, point, auth, of) = _browsers[request.RequestUri!.ToString()];
        var status = await Answer(of);
        if (status == HttpStatusCode.Created)
        {
            Senders.Enqueue(string.Join(' ', request.Headers.GetValues("Authorization")));
            Texts.Enqueue((of, Decrypt(await request.Content!.ReadAsByteArrayAsync(cancellationToken), key, point, auth)));
        }

        return new HttpResponseMessage(status);
    }

    private static string Decrypt(byte[] body, ECDiffieHellman key, byte[] point, byte[] auth)
    {
        var (salt, theirs, sealedText) = (body[..16], body[21..86], body[86..]);
        using var other = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = { X = theirs[1..33], Y = theirs[33..] } });
        var secret = HKDF.DeriveKey(HashAlgorithmName.SHA256, key.DeriveRawSecretAgreement(other.PublicKey), 32, auth, [.. "WebPush: info\0"u8, .. point, .. theirs]);
        using var aes = new AesGcm(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray()), 16);
        var plain = new byte[sealedText.Length - 16];
        aes.Decrypt(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 12, salt, "Content-Encoding: nonce\0"u8.ToArray()), sealedText[..^16], sealedText[^16..], plain);
        return Encoding.UTF8.GetString(plain[..^1]);
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var browser in _browsers.Values) browser.Key.Dispose();
        base.Dispose(disposing);
    }
}
