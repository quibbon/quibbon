using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Quibbon.Fleet;
using Quibbon.Owners;

namespace Quibbon.Tests;

/// <summary>The passkey of an owner, and the approval page that uses it.</summary>
internal sealed class TestPasskey(string name) : IDisposable
{
    public const string Page = "https://approve.example.com";

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _id = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(name));

    public string Line => $"{name}={_id}.{Base64Url.EncodeToString(_key.ExportSubjectPublicKeyInfo())}";

    /// <param name="origin">The address of the page, which the browser writes into the signature.</param>
    public OwnerSignature Sign(ToSign asked, string origin = Page)
    {
        var challenge = new Statement(asked.Server, asked.Machine, asked.Number, asked.Subject, asked.Choice, asked.Text).Challenge();
        var client = Encoding.UTF8.GetBytes($$"""{"type":"webauthn.get","challenge":"{{Base64Url.EncodeToString(challenge)}}","origin":"{{origin}}"}""");
        byte[] device = [.. SHA256.HashData("example.com"u8), 5, 0, 0, 0, 0];
        return new OwnerSignature(_id, Base64Url.EncodeToString(client), Base64Url.EncodeToString(device),
            Base64Url.EncodeToString(_key.SignData([.. device, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
    }

    public void Dispose() => _key.Dispose();
}
