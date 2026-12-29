using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Quibbon.Platform;
using Quibbon.Watches;

namespace Quibbon.Entrances;

/// <summary>How long the certificate of an entrance is still valid. Without one, nobody can come in to see that something is wrong.</summary>
/// <param name="name">What it is the certificate of, in the problem that it reports.</param>
public abstract class EntranceCertificateWatch(EntranceAccess access, string who, string name, CertificateSettings settings, TimeProvider clock) : IWatch
{
    public string Id => $"certificate-for-{who}";
    public TimeSpan Every => TimeSpan.FromHours(3);

    public Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(access.Certificate);
            return Task.FromResult(CertificateWatch.Judge(name, (certificate.NotBefore.ToUniversalTime(), certificate.NotAfter.ToUniversalTime()), settings.Days, clock.GetUtcNow().UtcDateTime));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new ProcessFailedException($"The certificate for {who} cannot be read: {e.Message}");
        }
    }
}

public sealed class PhoneCertificateWatch(PhoneAccess phone, CertificateSettings settings, TimeProvider clock) : EntranceCertificateWatch(phone, "phones", "the app for phones", settings, clock);

public sealed class ClientCertificateWatch(ClientAccess clients, CertificateSettings settings, TimeProvider clock) : EntranceCertificateWatch(clients, "clients", "the address for clients", settings, clock);
