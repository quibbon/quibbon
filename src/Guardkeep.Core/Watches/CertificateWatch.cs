using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>How long the certificate of a website is still valid, before visitors see a warning.</summary>
public sealed class CertificateWatch(WebsiteSettings site, CertificateSettings settings, TimeProvider clock) : IWatch
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public string Id => $"certificate:{site.Name}";
    public TimeSpan Every => TimeSpan.FromHours(3);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var url = new Uri(site.Url);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(url.IdnHost, url.Port, limit.Token);
            (DateTime From, DateTime To)? valid = null;
            // Only the dates are read here, and nothing is sent. Whether browsers trust it is what the check of the website finds out.
#pragma warning disable CA5359
            await using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            {
                if (certificate is not null)
                {
                    using var copy = new X509Certificate2(certificate);
                    valid = (copy.NotBefore.ToUniversalTime(), copy.NotAfter.ToUniversalTime());
                }

                return true;
            });
#pragma warning restore CA5359
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = url.IdnHost }, limit.Token);
            return Judge(site.Name, valid ?? throw new ProcessFailedException($"{url.Host} showed no certificate."), settings.Days, clock.GetUtcNow().UtcDateTime);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ProcessFailedException($"{url.Host} did not answer.");
        }
        catch (Exception e) when (e is SocketException or IOException or AuthenticationException)
        {
            throw new ProcessFailedException(e.Message);
        }
    }

    public static WatchReading Judge(string name, (DateTime From, DateTime To) valid, double days, DateTime now)
    {
        var left = (valid.To - now).TotalDays;
        // Certificates get shorter lives. One for six days is not in trouble on its first day.
        var limit = Math.Min(days, (valid.To - valid.From).TotalDays / 4);
        var line = string.Create(CultureInfo.InvariantCulture, $"Certificate of {name}: valid until {valid.To:yyyy-MM-dd}, {Math.Max(0, left):0} days left");
        return new WatchReading(left >= limit ? [] : [new Finding("", left <= 0 ? $"The certificate of {name} has expired" : $"The certificate of {name} expires soon", $"{line}. It should have been renewed by now.")], [line]);
    }
}
