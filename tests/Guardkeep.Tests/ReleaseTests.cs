using System.Security.Cryptography;
using System.Text;
using Guardkeep.Updates;

namespace Guardkeep.Tests;

public class ReleaseTests
{
    [Test]
    public void Only_a_signed_package_is_an_update()
    {
        using var folder = new TempFolder();
        using var ours = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var theirs = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keys = $"Some words.\n{ours.ExportSubjectPublicKeyInfoPem()}\r\n{next.ExportSubjectPublicKeyInfoPem()}\n";

        var package = Release("guardkeep-1.0.0-linux-x64.tar.gz", "new", ours);
        Assert.That(ReleaseSignature.Problem(package, keys), Is.Null);
        Assert.That(ReleaseSignature.Problem(Release("a.zip", "new", next), keys), Is.Null, "the second key counts too");
        Assert.That(ReleaseSignature.Problem(Release("b.zip", "new", theirs), keys), Does.Contain("wrong"));

        File.WriteAllText(package, "changed");
        Assert.That(ReleaseSignature.Problem(package, keys), Does.Contain("not the one"));
        File.WriteAllText($"{package}.sha256", Sum(package));
        Assert.That(ReleaseSignature.Problem(package, keys), Does.Contain("wrong"), "with a checksum that fits");
        File.Delete($"{package}.sha256.sig");
        Assert.That(ReleaseSignature.Problem(package, keys), Does.Contain("not signed"));

        // An old release under the name of a new one.
        var old = Release("guardkeep-0.9.0-linux-x64.tar.gz", "old", ours);
        var renamed = old.Replace("0.9.0", "2.0.0", StringComparison.Ordinal);
        foreach (var ending in new[] { "", ".sha256", ".sha256.sig" }) File.Copy(old + ending, renamed + ending);
        Assert.That(ReleaseSignature.Problem(renamed, keys), Does.Contain("not the one"));

        static string Sum(string path) => $"{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))}  {Path.GetFileName(path)}\n";

        string Release(string name, string content, ECDsa key)
        {
            var path = folder.File(name, content);
            var sum = Sum(path);
            File.WriteAllText($"{path}.sha256", sum);
            File.WriteAllText($"{path}.sha256.sig", Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(sum), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) + "\n");
            return path;
        }
    }
}
