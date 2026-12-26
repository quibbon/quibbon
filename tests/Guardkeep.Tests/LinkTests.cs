using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Guardkeep.Fleet;
using Guardkeep.Setup;
using Microsoft.Extensions.Logging.Abstractions;

namespace Guardkeep.Tests;

/// <summary>Who gets through to a Guardkeep that waits on an open port, and who does not.</summary>
public class LinkTests
{
    private TempFolder _folder = null!;
    private CancellationTokenSource _stop = null!;
    private Task _running = null!;
    private Identity _me = null!, _hub = null!, _stranger = null!;
    private int _port;
    private int _served;
    private string _known = "";

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.IPv6Any, 0) { Server = { DualMode = true } };
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [SetUp]
    public void SetUp()
    {
        (_folder, _stop, _port, _served) = (new TempFolder(), new CancellationTokenSource(), FreePort(), 0);
        (_me, _hub, _stranger) = (Key("me"), Key("hub"), Key("stranger"));
        _known = _hub.Id;
        _running = new LinkPort(_port, _me, id => id == _known, async (link, cancellation) =>
        {
            Interlocked.Increment(ref _served);
            while (await link.ReceiveAsync(cancellation) is { } message) await link.SendAsync(new LinkMessage(message.Id, Response: ServerResponse.Done), cancellation);
        }, NullLogger.Instance).RunAsync(_stop.Token);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _stop.CancelAsync();
        await _running;
        foreach (var one in new[] { _me, _hub, _stranger }) one.Dispose();
        _stop.Dispose();
        _folder.Dispose();
    }

    private Identity Key(string name) => Identity.LoadOrCreate(Path.Combine(_folder.Path, $"{name}.pem"));

    private Task<Link> CallAsync(Identity caller, string expected, bool test = false) => LinkCaller.CallAsync(new Peer("127.0.0.1", _port, expected), caller, test, default);

    private async Task WorksForTheHubAsync()
    {
        using var link = await CallAsync(_hub, _me.Id);
        await link.SendAsync(new LinkMessage(7, new ServerRequest(ServerOperation.Summary)), default);
        Assert.That((await link.ReceiveAsync(default)).Id, Is.EqualTo(7));
        Assert.That(link.PeerId, Is.EqualTo(_me.Id));
    }

    [Test]
    public void A_key_is_made_once_and_only_its_owner_can_read_it()
    {
        using var again = Key("me");
        Assert.That(again.Id, Is.EqualTo(_me.Id).And.Length.EqualTo(64));
        Assert.That(_hub.Id, Is.Not.EqualTo(_me.Id));
        if (!OperatingSystem.IsWindows()) Assert.That(File.GetUnixFileMode(Path.Combine(_folder.Path, "me.pem")), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
    }

    [Test]
    public async Task Only_the_known_key_gets_in()
    {
        await WorksForTheHubAsync();
        Assert.That(() => CallAsync(_stranger, _me.Id), Throws.InstanceOf<LinkException>().With.Message.Contains("refused the key"));
        Assert.That(() => CallAsync(_me, _me.Id), Throws.InstanceOf<LinkException>());
        Assert.That(_served, Is.EqualTo(1));

        _known = "";
        Assert.That(() => CallAsync(_hub, _me.Id), Throws.InstanceOf<LinkException>(), "removed since");
        Assert.That(_served, Is.EqualTo(1));
    }

    [Test]
    public void A_false_server_is_noticed() =>
        Assert.That(() => CallAsync(_hub, _stranger.Id), Throws.InstanceOf<LinkException>().With.Message.Contains("Somebody else answers"));

    [Test]
    public async Task Somebody_in_the_middle_is_noticed()
    {
        // It answers the hub with its own key and would pass everything on to the real server.
        var port = FreePort();
        using var stop = new CancellationTokenSource();
        var reached = false;
        var middle = new LinkPort(port, _stranger, _ => true, (_, _) => { reached = true; return Task.CompletedTask; }, NullLogger.Instance).RunAsync(stop.Token);

        Assert.That(() => LinkCaller.CallAsync(new Peer("127.0.0.1", port, _me.Id), _hub, false, default), Throws.InstanceOf<LinkException>().With.Message.Contains("Somebody else answers"));
        await stop.CancelAsync();
        await middle;
        Assert.That(reached, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Nobody_gets_in_without_a_key(bool afterTheHub)
    {
        if (afterTheHub) await WorksForTheHubAsync();
        var before = _served;
        Assert.That(await SpeaksAsync(SslProtocols.None), Is.False);
        Assert.That(_served, Is.EqualTo(before));
    }

    [Test]
    public async Task Old_versions_of_TLS_are_refused()
    {
#pragma warning disable SYSLIB0039, CA5397 // That is what is tested.
        Assert.That(await SpeaksAsync(SslProtocols.Tls11, _hub), Is.False);
#pragma warning restore SYSLIB0039, CA5397
        Assert.That(await SpeaksAsync(SslProtocols.Tls12, _hub), Is.True);
    }

    /// <summary>Calls with a TLS client that is not Guardkeep's own.</summary>
    /// <returns>Whether anything came back.</returns>
    private async Task<bool> SpeaksAsync(SslProtocols protocols, Identity? key = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", _port);
        await using var tls = new SslStream(client.GetStream());
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Guid.NewGuid().ToString("N"),
                EnabledSslProtocols = protocols,
                ClientCertificateContext = key?.Certificate,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
#pragma warning disable CA5359 // A stranger does not care who answers.
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
#pragma warning restore CA5359
            });
            return await tls.ReadAsync(new byte[16]) > 0;
        }
        catch (Exception e) when (e is IOException or AuthenticationException)
        {
            return false;
        }
    }

    [Test]
    public async Task Rubbish_and_slow_callers_do_not_disturb()
    {
        var silent = new List<TcpClient>();
        try
        {
            foreach (var bytes in new[] { "GET / HTTP/1.1\r\n\r\n"u8.ToArray(), [0x16, 3, 1, 0xff, 0xff, 1], new byte[100_000] })
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", _port);
                await client.GetStream().WriteAsync(bytes);
            }

            await WorksForTheHubAsync();

            // More than the places for one address: the later ones are cut off at once, the first ones after a few seconds.
            for (var i = 0; i < 100; i++)
            {
                var client = new TcpClient();
                silent.Add(client);
                await client.ConnectAsync("127.0.0.1", _port);
            }

            await Task.Delay(Link.OpeningTime + TimeSpan.FromSeconds(1));
            await WorksForTheHubAsync();
        }
        finally
        {
            foreach (var client in silent) client.Dispose();
        }
    }

    [Test]
    public async Task A_test_call_is_not_served()
    {
        using (await CallAsync(_hub, _me.Id, test: true))
        {
        }

        await WorksForTheHubAsync();
        Assert.That(_served, Is.EqualTo(1));
    }

    [Test]
    public async Task Calls_go_on_until_the_other_side_is_there()
    {
        var port = FreePort();
        var failed = new TaskCompletionSource<string>();
        var connected = new TaskCompletionSource();
        using var stop = new CancellationTokenSource();
        var calling = LinkCaller.KeepCallingAsync(new Peer("127.0.0.1", port, _me.Id), _hub, _ =>
        {
            connected.TrySetResult();
            return Task.Delay(Timeout.Infinite, stop.Token);
        }, error => failed.TrySetResult(error), stop.Token);
        Assert.That(await failed.Task.WaitAsync(TimeSpan.FromSeconds(15)), Is.Not.Empty);
        var late = new LinkPort(port, _me, _hub.Id.Equals, (_, cancellation) => Task.Delay(Timeout.Infinite, cancellation), NullLogger.Instance).RunAsync(stop.Token);

        await connected.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await stop.CancelAsync();
        await Task.WhenAll(calling, late);
    }

    [Test]
    public void One_IPv6_caller_counts_as_one() =>
        Assert.That(new[] { "2001:db8:1:2:3::4", "::ffff:192.0.2.1", "192.0.2.1" }.Select(a => LinkPort.Network(IPAddress.Parse(a)).ToString()), Is.EqualTo(new[] { "2001:db8:1:2::", "192.0.2.1", "192.0.2.1" }));

    [Test]
    public void The_line_that_people_copy()
    {
        var id = string.Concat(Enumerable.Repeat("0a", 32));
        Assert.That(new[] { id, $" web1.example.com/{id.ToUpperInvariant()}\n", $"192.0.2.1:99/{id}", $"[2001:db8::1]:99/{id}" }.Select(l => Peer.Parse(l)?.ToString()),
            Is.EqualTo(new[] { id, $"web1.example.com:5089/{id}", $"192.0.2.1:99/{id}", $"[2001:db8::1]:99/{id}" }));
        Assert.That(new[] { "", id[1..], $"https://web1/{id}", $"web1:0/{id}", $"web1:70000/{id}", $"-x/{id}", $"a b/{id}", $"{id}/" }.Select(Peer.Parse), Is.All.Null);
    }

    [Test]
    public void Joining_and_leaving_a_hub_does_not_touch_the_settings()
    {
        var path = _folder.File("guardkeep.json", "{ /* mine */ }");
        Assert.That(TrustCommand.Join(path, "nonsense", false), Is.EqualTo(2));
        Assert.That(File.Exists(TrustCommand.FileFor(path)), Is.False);

        Assert.That(TrustCommand.Join(path, _hub.Id, true), Is.Zero);
        Assert.That(File.ReadAllText(TrustCommand.FileFor(path)), Does.Contain(_hub.Id).And.Contain("manage"));
        Assert.That(TrustCommand.AddDevice(path, $"laptop={_stranger.Id}"), Is.Zero);
        Assert.That(new[] { $"laptop={_me.Id}", $"other={_stranger.Id}", "other=x", $"a b={_me.Id}", "other", $"other=host/{_me.Id}" }.Select(d => TrustCommand.AddDevice(path, d)), Is.All.EqualTo(2));
        TrustCommand.Leave(path);
        Assert.That(File.ReadAllText(TrustCommand.FileFor(path)), Does.Contain(_stranger.Id), "a PC stays when the server leaves its hub");
        Assert.That(TrustCommand.RemoveDevice(path, "phone"), Is.EqualTo(2));
        Assert.That(TrustCommand.RemoveDevice(path, "laptop"), Is.Zero);
        Assert.That(File.ReadAllText(TrustCommand.FileFor(path)), Does.Not.Contain(_stranger.Id));
        Assert.That(File.ReadAllText(TrustCommand.FileFor(path)), Does.Not.Contain(_hub.Id));
        Assert.That(File.ReadAllText(path), Is.EqualTo("{ /* mine */ }"));
    }

    [Test]
    public void Private_addresses_are_not_offered() =>
        Assert.That(new[] { "10.1.2.3", "172.17.0.1", "192.168.1.2", "100.64.0.1", "169.254.1.1", "127.0.0.1", "198.51.100.7", "172.32.0.1" }.Where(a => TrustCommand.IsPublic(IPAddress.Parse(a))), Is.EqualTo(new[] { "198.51.100.7", "172.32.0.1" }));
}
