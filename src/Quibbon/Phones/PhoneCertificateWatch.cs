using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Quibbon.Platform;
using Quibbon.Watches;

namespace Quibbon.Phones;

/// <summary>How long the certificate for phones is still valid. Without one, nobody can open the app to see that something is wrong.</summary>
public sealed class PhoneCertificateWatch(PhoneAccess phone, CertificateSettings settings, TimeProvider clock) : IWatch
{
    public string Id => "certificate-for-phones";
    public TimeSpan Every => TimeSpan.FromHours(3);

    public Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(phone.Certificate);
            return Task.FromResult(CertificateWatch.Judge("the app for phones", (certificate.NotBefore.ToUniversalTime(), certificate.NotAfter.ToUniversalTime()), settings.Days, clock.GetUtcNow().UtcDateTime));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new ProcessFailedException($"The certificate for phones cannot be read: {e.Message}");
        }
    }
}
