using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Quibbon.Entrances;

/// <summary>The certificate of an entrance. A tool such as certbot renews the files, and the new ones are used without a restart.</summary>
public sealed class EntranceCertificate(EntranceAccess settings, string who, ILogger logger)
{
    private static readonly TimeSpan BetweenLooks = TimeSpan.FromMinutes(1);
    private readonly Lock _lock = new();
    private SslStreamCertificateContext? _current;
    private (DateTime, DateTime) _files;
    private long _looked;
    private string _problem = "";

    /// <returns>Null when there is none that can be used.</returns>
    public SslStreamCertificateContext? Get()
    {
        lock (_lock)
        {
            if (_looked != 0 && TimeProvider.System.GetElapsedTime(_looked) < BetweenLooks) return _current;
            _looked = TimeProvider.System.GetTimestamp();
            try
            {
                var files = (File.GetLastWriteTimeUtc(settings.Certificate), File.GetLastWriteTimeUtc(settings.Key));
                if (_current is not null && files == _files) return _current;
                (_current, _files, _problem) = (Read(settings), files, "");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // The old one is better than none. It says so once, not for every caller.
                if (_problem != e.Message) logger.LogError("The certificate for {Who} cannot be read: {Error}", who, e.Message);
                _problem = e.Message;
            }

            return _current;
        }
    }

    /// <exception cref="CryptographicException">The files do not fit together, or are no PEM files.</exception>
    internal static SslStreamCertificateContext Read(EntranceAccess settings)
    {
        using var read = X509Certificate2.CreateFromPemFile(settings.Certificate, settings.Key);
        // Windows cannot use a key for TLS that is only in memory.
        var own = X509CertificateLoader.LoadPkcs12(read.Export(X509ContentType.Pkcs12), null);
        var all = new X509Certificate2Collection();
        all.ImportFromPemFile(settings.Certificate);
        return SslStreamCertificateContext.Create(own, all, offline: true);
    }
}
