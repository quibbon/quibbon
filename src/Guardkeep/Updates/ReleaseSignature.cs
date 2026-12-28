using System.Security.Cryptography;
using System.Text;

namespace Guardkeep.Updates;

/// <summary>
/// Whether a downloaded package is a release. The keys are in the program that is already on the server, so whoever takes over the place of the
/// downloads cannot exchange them too. The signature is made by sign-release.ps1, over the file with the checksum, which also names the package
/// and with it the version. So an old package cannot be given out as a new one.
/// </summary>
public static class ReleaseSignature
{
    public const int Good = 0, Bad = 1, NoKey = 3;

    /// <summary>For the scripts that download an update.</summary>
    /// <param name="package">The package. Its checksum and signature are next to it, with the endings .sha256 and .sha256.sig.</param>
    public static int Run(string package)
    {
        using var stream = typeof(ReleaseSignature).Assembly.GetManifestResourceStream("release-key.pem")!;
        using var reader = new StreamReader(stream);
        var keys = reader.ReadToEnd();
        if (!PemEncoding.TryFind(keys, out _))
        {
            Console.Error.WriteLine("This Guardkeep was built without a key for releases, so it cannot check signatures.");
            return NoKey;
        }

        if (Problem(package, keys) is not { } problem) return Good;
        Console.Error.WriteLine(problem);
        return Bad;
    }

    /// <returns>Why it is no release, or null when it is one.</returns>
    internal static string? Problem(string package, string keys)
    {
        try
        {
            var checksum = File.ReadAllBytes($"{package}.sha256");
            if (!File.Exists($"{package}.sha256.sig")) return "The release is not signed.";
            var signature = Convert.FromBase64String(File.ReadAllText($"{package}.sha256.sig"));
            if (!IsSigned(checksum, signature, keys)) return "The signature of the release is wrong.";
            using var content = File.OpenRead(package);
            var expected = $"{Convert.ToHexStringLower(SHA256.HashData(content))}  {Path.GetFileName(package)}";
            return Encoding.UTF8.GetString(checksum).TrimEnd('\r', '\n') == expected ? null : "The package is not the one that was signed.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or CryptographicException)
        {
            return $"The signature of the release cannot be checked: {e.Message}";
        }
    }

    private static bool IsSigned(byte[] data, byte[] signature, string keys)
    {
        for (var rest = keys.AsSpan(); PemEncoding.TryFind(rest, out var found); rest = rest[found.Location.End..])
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(rest[found.Location]);
            if (key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return true;
        }

        return false;
    }
}
