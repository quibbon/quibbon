using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Guardkeep.Fleet;

/// <summary>
/// The key of this Guardkeep. Its fingerprint is the id that other ones store. TLS wants a certificate around the key, so there is one, but
/// nothing in it counts except the key. The name says nothing to those who scan ports.
/// </summary>
public sealed class Identity : IDisposable
{
    private readonly X509Certificate2 _certificate;

    private Identity(ECDsa key)
    {
        var now = DateTimeOffset.UtcNow;
        using var made = new CertificateRequest("CN=server", key, HashAlgorithmName.SHA256).CreateSelfSigned(now.AddYears(-1), now.AddYears(30));
        // Windows can only use a key for TLS that was imported.
        _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        Certificate = SslStreamCertificateContext.Create(_certificate, additionalCertificates: null, offline: true);
        Id = IdOf(_certificate);
    }

    public string Id { get; }

    public SslStreamCertificateContext Certificate { get; }

    public void Dispose() => _certificate.Dispose();

    /// <param name="path">Only the account of Guardkeep and administrators may read this file.</param>
    public static Identity LoadOrCreate(string path)
    {
        if (!File.Exists(path)) Create(path);
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(path));
        return new Identity(key);
    }

    private static void Create(string path)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(temp, options)) writer.Write(key.ExportPkcs8PrivateKeyPem());
        try
        {
            File.Move(temp, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another start was faster. Its key counts.
            File.Delete(temp);
        }
    }

    public static string IdOf(X509Certificate certificate)
    {
        using var copy = new X509Certificate2(certificate);
        return Convert.ToHexStringLower(SHA256.HashData(copy.PublicKey.ExportSubjectPublicKeyInfo()));
    }
}
