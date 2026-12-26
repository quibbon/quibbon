using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Guardkeep.Incidents;
using Guardkeep.Platform;

namespace Guardkeep.Fleet;

/// <summary>One message between a server and its hub. The hub sends requests, the server answers them. One with neither is a sign of life.</summary>
/// <param name="Test">In the first message: the caller only wants to know whether it would be let in.</param>
public sealed record LinkMessage(long Id = 0, ServerRequest? Request = null, ServerResponse? Response = null, bool Test = false);

/// <summary>The connection could not be made, or ended.</summary>
public sealed class LinkException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// A connection between a server and its hub over TLS. Each side proves with its key who it is, and nothing is read from anybody else.
/// It does not matter which side called. Several senders may share it.
/// </summary>
public sealed class Link : IDisposable
{
    /// <summary>For everything until both sides know each other.</summary>
    public static readonly TimeSpan OpeningTime = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan SignOfLife = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LongestSilence = TimeSpan.FromSeconds(45);

    private readonly SslStream _stream;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private Task? _life;

    private Link(SslStream stream, string peerId) => (_stream, PeerId) = (stream, peerId);

    /// <summary>The proven id of the other side.</summary>
    public string PeerId { get; }

    /// <summary>The bare connection, for a use without messages.</summary>
    public Stream Stream => _stream;

    /// <summary>The other side only wanted to know whether it is let in.</summary>
    public bool IsTest { get; private set; }

    /// <summary>Also ends the reading and sending that is going on.</summary>
    public void Dispose()
    {
        // The semaphore and the token source hold no handle, and a late sender must not find them disposed.
        _closed.Cancel();
        _stream.Dispose();
    }

    /// <summary>Calls the other side over a connected stream.</summary>
    /// <param name="id">The only id that is accepted.</param>
    public static Task<Link> CallAsync(Stream stream, Identity me, string id, bool test, CancellationToken cancellation) =>
        OpenAsync(stream, (tls, accepts) => tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            // Not looked at, because the key says who it is. Windows remembers sessions, and the key they began with, under this name, so
            // it is a new one each time.
            TargetHost = Guid.NewGuid().ToString("N"),
            ClientCertificateContext = me.Certificate,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            AllowTlsResume = false,
            AllowRenegotiation = false,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, certificate, _, _) => accepts(certificate),
        }, cancellation), id.Equals, test, cancellation);

    /// <summary>Answers a call.</summary>
    /// <param name="isKnown">Whether to accept an id.</param>
    public static Task<Link> AnswerAsync(Stream stream, Identity me, Predicate<string> isKnown, CancellationToken cancellation) =>
        OpenAsync(stream, (tls, accepts) => tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = me.Certificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            AllowTlsResume = false,
            AllowRenegotiation = false,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, certificate, _, _) => accepts(certificate),
        }, cancellation), isKnown, test: false, cancellation);

    private static bool Accepts(X509Certificate? certificate, Predicate<string> isKnown) => certificate is not null && isKnown(Identity.IdOf(certificate));

    private static async Task<Link> OpenAsync(Stream stream, Func<SslStream, Func<X509Certificate?, bool>, Task> authenticate, Predicate<string> isKnown, bool test, CancellationToken cancellation)
    {
        const string RefusedMe = "The other side refused the key of this Guardkeep. Does it know its id?";
        var tls = new SslStream(stream);
        bool? accepted = null;
        try
        {
            try
            {
                await authenticate(tls, certificate => (accepted = Accepts(certificate, isKnown)).Value);
            }
            catch (Exception e) when (e is AuthenticationException or IOException)
            {
                throw new LinkException(accepted switch
                {
                    true => RefusedMe,
                    false => "Somebody else answers there: the key does not belong to the stored id.",
                    null => "It does not answer like a Guardkeep that waits for calls.",
                }, e);
            }

            // The handshake has checked this already. Everything depends on it, so it does not depend on the TLS library alone.
            if (!Accepts(tls.RemoteCertificate, isKnown)) throw new LinkException("The other side did not prove its key.");

            var link = new Link(tls, Identity.IdOf(tls.RemoteCertificate!));
            await Frames.WriteAsync(tls, new LinkMessage(Test: test), IncidentStore.Json, cancellation);
            try
            {
                // With TLS 1.3 a caller is told only now whether the other side accepts it.
                link.IsTest = (await Frames.ReadAsync<LinkMessage>(tls, IncidentStore.Json, LongestSilence, cancellation)).Test;
            }
            catch (IOException e)
            {
                throw new LinkException(RefusedMe, e);
            }

            return link;
        }
        catch
        {
            await tls.DisposeAsync();
            throw;
        }
    }

    private async Task ShowLifeAsync()
    {
        using var timer = new PeriodicTimer(SignOfLife);
        try
        {
            while (await timer.WaitForNextTickAsync(_closed.Token)) await SendAsync(new LinkMessage(), _closed.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // Whoever reads notices it too.
        }
    }

    /// <param name="cancellation">Ends the waiting. A message that has begun is still sent to its end, because half of one would break the rest.</param>
    /// <exception cref="IOException">The connection is broken.</exception>
    public async Task SendAsync(LinkMessage message, CancellationToken cancellation)
    {
        await _sending.WaitAsync(cancellation);
        await SendWholeAsync(message).WaitAsync(cancellation);
    }

    private async Task SendWholeAsync(LinkMessage message)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            await Frames.WriteAsync(_stream, message, IncidentStore.Json, limit.Token);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            Dispose();
            throw new LinkException("The connection broke.", e);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>The next request or response. From the first call on, this side also shows signs of life.</summary>
    /// <exception cref="IOException">The connection ended.</exception>
    /// <exception cref="JsonException">This is not a message.</exception>
    public async Task<LinkMessage> ReceiveAsync(CancellationToken cancellation)
    {
        _life ??= ShowLifeAsync();
        try
        {
            while (true)
            {
                var message = await Frames.ReadAsync<LinkMessage>(_stream, IncidentStore.Json, LongestSilence, cancellation);
                if (message.Request is not null || message.Response is not null) return message;
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException)
        {
            throw new LinkException("The connection was closed.", e);
        }
    }
}
