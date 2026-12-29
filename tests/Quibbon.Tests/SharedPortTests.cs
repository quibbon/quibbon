using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Quibbon.Tests;

/// <summary>What a web server writes before it passes a connection on.</summary>
public class ProxyHeaderTests
{
    private const string Good = "PROXY TCP4 203.0.113.7 198.51.100.1 50000 443\r\n";

    /// <param name="hex">Kind, family, addresses with ports, and what else is there.</param>
    private static byte[] Binary(string hex, int? length = null)
    {
        var all = Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));
        var rest = length ?? all.Length - 2;
        return [.. "\r\n\r\n\0\r\nQUIT\n"u8, .. all[..2], (byte)(rest >> 8), (byte)rest, .. all[2..]];
    }

    private const string V4 = "CB007107 C6336401 C350 01BB", V6 = "20010DB8000000000000000000000007 20010DB8000000000000000000000001 C350 01BB";

    [TestCase(Good, "203.0.113.7:50000")]
    [TestCase("PROXY TCP6 2001:db8::7 2001:db8::1 50000 443\r\n", "[2001:db8::7]:50000")]
    [TestCase("PROXY TCP6 2001:0DB8:0:0:0:0:0:7 2001:db8::1 0 65535\r\n", "[2001:db8::7]:0")]
    [TestCase("PROXY TCP6 ::ffff:203.0.113.7 ::ffff:198.51.100.1 50000 443\r\n", "203.0.113.7:50000")]
    [TestCase("PROXY UNKNOWN\r\n", null)]
    [TestCase("PROXY UNKNOWN 203.0.113.7 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY UDP4 203.0.113.7 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP5 203.0.113.7 198.51.100.1 50000 443\r\n", null)]
    [TestCase("proxy TCP4 203.0.113.7 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 2001:db8::7 2001:db8::1 50000 443\r\n", null)]
    [TestCase("PROXY TCP6 203.0.113.7 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.07 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 1 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 0xcb.0.113.7 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.256 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.7 nonsense 50000 443\r\n", null)]
    [TestCase("PROXY TCP6 fe80::7%2 2001:db8::1 50000 443\r\n", null)]
    [TestCase("PROXY TCP6 [2001:db8::7] 2001:db8::1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.7 198.51.100.1 65536 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.7 198.51.100.1 050 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.7 198.51.100.1 -1 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.7 198.51.100.1 50000\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.7 198.51.100.1 50000 443 \r\n", null)]
    [TestCase("PROXY TCP4  203.0.113.7 198.51.100.1 50000 443\r\n", null)]
    [TestCase("PROXY TCP4 203.0.113.7 198.51.100.1 50000 443\n\r\n", null)]
    [TestCase("GET / HTTP/1.1\r\n", null)]
    [TestCase("\u0016\u0003\u0001", null, TestName = "TLS_without_a_line_before_it_is_refused")]
    public void A_line_is_read_strictly(string line, string? caller)
    {
        var bytes = Encoding.Latin1.GetBytes(line);
        Assert.That(ProxyHeader.Read([.. bytes, 0x16, 0x03], out var length)?.ToString(), Is.EqualTo(caller));
        Assert.That(length, Is.EqualTo(caller is null ? -1 : bytes.Length), "what comes after it stays");
    }

    [TestCase("21 11 " + V4, "203.0.113.7:50000")]
    [TestCase("21 21 " + V6, "[2001:db8::7]:50000")]
    [TestCase("21 21 00000000000000000000FFFFCB007107 00000000000000000000FFFFC6336401 C350 01BB", "203.0.113.7:50000")]
    [TestCase("21 11 " + V4 + " 04 0002 0000 01 0000", "203.0.113.7:50000", Description = "with more, which fits")]
    [TestCase("21 11 " + V4 + " 04 0003 0000", null, Description = "with more, which does not fit")]
    [TestCase("21 11 " + V4 + " 04", null)]
    [TestCase("20 00", null, Description = "LOCAL")]
    [TestCase("20 11 " + V4, null, Description = "LOCAL with an address")]
    [TestCase("21 00", null, Description = "UNKNOWN")]
    [TestCase("21 12 " + V4, null, Description = "UDP")]
    [TestCase("21 31 " + V4, null, Description = "a socket file")]
    [TestCase("11 11 " + V4, null, Description = "another version")]
    [TestCase("22 11 " + V4, null, Description = "another command")]
    [TestCase("21 11 CB007107 C6336401 C350", null, Description = "too short")]
    [TestCase("21 21 " + V4, null, Description = "too short for IPv6")]
    public void A_binary_header_is_read_strictly(string hex, string? caller)
    {
        var bytes = Binary(hex);
        Assert.That(ProxyHeader.Read([.. bytes, 0x16, 0x03], out var length)?.ToString(), Is.EqualTo(caller));
        Assert.That(length, Is.EqualTo(caller is null ? -1 : bytes.Length));
    }

    [Test]
    public void It_waits_only_while_the_rest_can_still_come()
    {
        foreach (var whole in new[] { Encoding.ASCII.GetBytes(Good), Binary("21 11 " + V4), Binary("21 21 " + V6 + " 04 0002 0000") })
            for (var i = 0; i < whole.Length; i++)
            {
                Assert.That(ProxyHeader.Read(whole.AsSpan(0, i), out var length), Is.Null);
                Assert.That(length, Is.Zero, $"{i} bytes");
            }

        // Never longer than it can be.
        Assert.That(ProxyHeader.Read(Encoding.ASCII.GetBytes("PROXY TCP4 " + new string('1', 96)), out var long1), Is.Null);
        Assert.That(ProxyHeader.Read(Binary("21 11 " + V4, length: 513), out var long2), Is.Null);
        Assert.That(ProxyHeader.Read(Encoding.ASCII.GetBytes("PROXY TCP4 " + new string('1', 95)), out var notYet), Is.Null);
        Assert.That((long1, long2, notYet), Is.EqualTo((-1, -1, 0)));
    }
}

/// <summary>The address for clients behind a web server that has the port for websites too.</summary>
public partial class FleetTests
{
    private static string LineOf(string caller) => $"PROXY TCP{(caller.Contains(':', StringComparison.Ordinal) ? 6 : 4)} {caller} {(caller.Contains(':', StringComparison.Ordinal) ? "2001:db8::1" : "198.51.100.1")} 50000 443\r\n";

    /// <summary>Sends these parts one after the other, and then reads until the end.</summary>
    /// <returns>What came back, and how long it took.</returns>
    private static async Task<(int Bytes, TimeSpan Took)> SendAsync(int port, params byte[][] parts)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        client.NoDelay = true;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var stream = client.GetStream();
        var all = 0;
        try
        {
            foreach (var part in parts)
            {
                await stream.WriteAsync(part);
                await Task.Delay(30);
            }

            var buffer = new byte[1000];
            while (await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(20)) is > 0 and var read) all += read;
        }
        catch (IOException)
        {
            // It was closed while something was still on its way.
        }

        return (all, watch.Elapsed);
    }

    /// <returns>An encrypted connection, as a browser opens it through the web server, or null when there is none.</returns>
    private static async Task<SslStream?> EncryptAsync(int port, params byte[][] parts)
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port);
        var encrypted = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, _) => certificate!.Subject == $"CN={CareHost}");
        try
        {
            foreach (var part in parts)
            {
                await client.GetStream().WriteAsync(part);
                await Task.Delay(10);
            }

            await encrypted.AuthenticateAsClientAsync(CareHost).WaitAsync(TimeSpan.FromSeconds(20));
            return encrypted;
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException)
        {
            await encrypted.DisposeAsync();
            return null;
        }
    }

    [Test]
    public async Task Behind_a_web_server_somebody_signs_in_under_the_public_address_and_is_known_by_the_real_one()
    {
        var care = await OpenForClientsAsync(behind: true);
        Assert.That(care.Settings.ClientAccess.Url, Is.EqualTo($"https://{CareHost}"));
        using var mia = new Visitor(care.Port, "203.0.113.7");
        Assert.That((await mia.JoinAsync(InviteOf("mia", care.Miller))).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(AuditText, Does.Contain("203.0.113.7").And.Not.Contain("127.0.0.1"));
        Assert.That(string.Join('\n', _announced.Texts), Does.Contain("from 203.0.113.7"));

        // The same person over IPv6, and over an address of IPv4 that is written like one of IPv6.
        foreach (var (from, shown) in new[] { ("2001:db8::7", "2001:db8::7"), ("::ffff:203.0.113.9", "203.0.113.9") })
        {
            using var again = new Visitor(care.Port, from);
            Assert.That((await again.SignInAsync(mia.Own)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(AuditText, Does.Contain($"\"{shown}\""));
        }

        Assert.That(AuditText, Does.Not.Contain("::ffff"));
    }

    [Test]
    public async Task Behind_a_web_server_every_connection_says_first_who_calls()
    {
        var care = await OpenForClientsAsync(behind: true);
        var line = Encoding.ASCII.GetBytes(LineOf("203.0.113.7"));
        byte[] binary = [.. "\r\n\r\n\0\r\nQUIT\n"u8, 0x21, 0x11, 0, 12, 203, 0, 113, 7, 198, 51, 100, 1, 0xc3, 0x50, 1, 0xbb];

        // Complete, in two parts, and byte by byte.
        foreach (var parts in new byte[][][] { [line], [line[..9], line[9..]], [.. line.Select(b => new[] { b })], [binary], [binary[..14], binary[14..]], [.. binary.Select(b => new[] { b })] })
        {
            await using var encrypted = await EncryptAsync(care.Port, parts);
            Assert.That(encrypted, Is.Not.Null, $"{parts.Length} parts");
        }

        // Without a header, as somebody on this machine would call.
        Assert.That(await EncryptAsync(care.Port), Is.Null);
        foreach (var wrong in new[] { "PROXY UNKNOWN\r\n", "PROXY TCP4 nonsense\r\n", "GET / HTTP/1.1\r\nHost: care.example.test\r\n\r\n", "\r\n\r\n\0\r\nQUIT\n\u0020\0\0\0", $"PROXY TCP4 {new string('1', 5000)}" })
        {
            var (bytes, took) = await SendAsync(care.Port, Encoding.Latin1.GetBytes(wrong));
            Assert.That(bytes, Is.Zero, wrong);
            Assert.That(took, Is.LessThan(TimeSpan.FromSeconds(4)), wrong);
        }

        // One header only: a second one is no TLS.
        Assert.That(await EncryptAsync(care.Port, line, line), Is.Null);
    }

    [Test]
    public async Task Behind_a_web_server_silent_connections_end_soon_and_block_nobody()
    {
        var care = await OpenForClientsAsync(behind: true);
        var silent = Enumerable.Range(0, 200).Select(i => SendAsync(care.Port, i % 2 == 0 ? [] : [Encoding.ASCII.GetBytes("PROXY TC")])).ToList();
        await Task.Delay(500);
        using var mia = new Visitor(care.Port, "203.0.113.7");
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized), "answered while they wait");
        var ended = await Task.WhenAll(silent);
        Assert.That(ended.Select(e => e.Bytes), Is.All.Zero);
        Assert.That(ended.Select(e => e.Took), Is.All.LessThan(TimeSpan.FromSeconds(15)));
    }

    [Test]
    public async Task Behind_a_web_server_each_caller_has_limits_of_their_own()
    {
        var care = await OpenForClientsAsync(behind: true);
        var open = new List<SslStream>();
        try
        {
            // All connections of one network. An address of IPv4 counts as the same in both ways to write it.
            for (var i = 0; i < 30; i++) open.Add((await EncryptAsync(care.Port, Encoding.ASCII.GetBytes(i % 2 == 0 ? LineOf("203.0.113.7") : LineOf("::ffff:203.0.113.7"))))!);
            Assert.That(open, Has.None.Null);
            Assert.That(await EncryptAsync(care.Port, Encoding.ASCII.GetBytes(LineOf("203.0.113.7"))), Is.Null);
            foreach (var other in new[] { "203.0.113.8", "2001:db8::7", "127.0.0.1" })
            {
                await using var encrypted = await EncryptAsync(care.Port, Encoding.ASCII.GetBytes(LineOf(other)));
                Assert.That(encrypted, Is.Not.Null, other);
            }
        }
        finally
        {
            foreach (var one in open.OfType<SslStream>()) await one.DisposeAsync();
        }

        // And the questions of strangers.
        using var eve = new Visitor(care.Port, "192.0.2.66");
        using var mia = new Visitor(care.Port, "192.0.2.67");
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 70; i++) answers.Add((await eve.PostAsync("/api/client/ask")).StatusCode);
        Assert.That(answers, Has.Some.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That((await mia.PostAsync("/api/client/ask")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Behind_a_web_server_only_this_machine_reaches_the_port()
    {
        var care = await OpenForClientsAsync(behind: true);
        var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(l => l.Port == care.Port).Select(l => l.Address).ToList();
        Assert.That(listening, Does.Contain(IPAddress.Loopback));
        Assert.That(listening.All(IPAddress.IsLoopback), Is.True, string.Join(' ', listening));
        foreach (var address in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)))
        {
            using var client = new TcpClient();
            Assert.That(async () => await client.ConnectAsync(address, care.Port).WaitAsync(TimeSpan.FromSeconds(5)), Throws.InstanceOf<SocketException>().Or.InstanceOf<TimeoutException>(), $"{address}");
        }
    }

    /// <summary>Otherwise anybody on the internet could call under the address of somebody else.</summary>
    [Test]
    public async Task Without_the_setting_nobody_can_say_who_calls()
    {
        var care = await OpenForClientsAsync();
        Assert.That(await EncryptAsync(care.Port, Encoding.ASCII.GetBytes(LineOf("203.0.113.7"))), Is.Null);
        await using (var encrypted = await EncryptAsync(care.Port)) Assert.That(encrypted, Is.Not.Null);
        using var mia = await JoinAsync(care, "mia", care.Miller);
        Assert.That(AuditText, Does.Contain("127.0.0.1").And.Not.Contain("203.0.113.7"));
    }

    [Test]
    public async Task The_port_behind_a_web_server_is_one_of_its_own_and_systemd_opens_none()
    {
        var care = await OpenForClientsAsync(behind: true);
        var settings = care.Settings;
        Assert.That(SettingsCheck.Problems(settings), Is.Empty);
        Assert.That(EntrancePort.ForSystemd(settings), Is.Null);
        settings.ClientAccess.BehindPort = 0;
        Assert.That((EntrancePort.ForSystemd(settings), SettingsCheck.Problems(settings).Count), Is.EqualTo((443, 0)));
        (settings.Phone.Url, settings.Phone.Certificate, settings.Phone.Key) = ("https://sre.example.test:5443", settings.ClientAccess.Certificate, settings.ClientAccess.Key);
        foreach (var port in new[] { -1, 80, 443, 1023, 65536, settings.Port, 5088, 5443 })
        {
            settings.ClientAccess.BehindPort = port;
            Assert.That(SettingsCheck.Problems(settings), Has.Some.Contains("clientAccess.behindPort"), $"{port}");
        }

        (settings.ClientAccess.Url, settings.ClientAccess.BehindPort) = ($"https://{CareHost}:5444", 5444);
        Assert.That(SettingsCheck.Problems(settings), Has.Count.EqualTo(1).And.Some.Contains("clientAccess.behindPort needs a port of its own"));
        Assert.That(SettingsCheck.Problems(new Settings { ClientAccess = { BehindPort = 5444 } }), Has.Some.Contains("behindPort, but no url"));
        Assert.That(EntrancePort.TakenBy(5444, "LISTEN 0 5 127.0.0.1:5444 0.0.0.0:* users:((\"python3\",pid=4,fd=6))", "behindPort"),
            Is.EqualTo("Port 5444, which clientAccess.behindPort needs, is already used on this server by python3. Give clientAccess.behindPort another port, or free this one."));
    }
}
