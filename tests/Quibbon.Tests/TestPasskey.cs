using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Quibbon.Fleet;
using Quibbon.Owners;

namespace Quibbon.Tests;

/// <summary>The passkey of an owner, and the approval page that uses it.</summary>
/// <param name="page">Where it signs.</param>
/// <param name="key">Of a passkey that is there already, with its <paramref name="id"/>.</param>
internal sealed class TestPasskey(string name, string page = TestPasskey.Page, ECDsa? key = null, byte[]? id = null) : IDisposable
{
    public const string Page = "https://approve.example.com";

    private readonly ECDsa _key = key ?? ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _id = Base64Url.EncodeToString(id ?? Encoding.UTF8.GetBytes(name));

    public string Line => $"{name}={_id}.{Base64Url.EncodeToString(_key.ExportSubjectPublicKeyInfo())}";

    /// <param name="origin">The address of the page, which the browser writes into the signature.</param>
    public OwnerSignature Sign(ToSign asked, string origin = "") => Sign(new Statement(asked.Server, asked.Machine, asked.Number, asked.Subject, asked.Choice, asked.Text).Challenge(), origin);

    public PeopleSignature Sign(PeopleList list, string number = "salt") => new(number, Sign(list.Challenge(number), ""));

    /// <summary>This passkey on a list.</summary>
    public OwnerKey Key(bool onlyApproves = false) => OwnerKey.Parse(Line)! with { OnlyApproves = onlyApproves };

    private OwnerSignature Sign(byte[] challenge, string origin)
    {
        if (origin.Length == 0) origin = page;
        var client = Encoding.UTF8.GetBytes($$"""{"type":"webauthn.get","challenge":"{{Base64Url.EncodeToString(challenge)}}","origin":"{{origin}}"}""");
        byte[] device = [.. SHA256.HashData(Encoding.UTF8.GetBytes(OwnerDesk.DomainOf(new Uri(page)))), 5, 0, 0, 0, 0];
        return new OwnerSignature(_id, Base64Url.EncodeToString(client), Base64Url.EncodeToString(device),
            Base64Url.EncodeToString(_key.SignData([.. device, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
    }

    public void Dispose()
    {
        if (key is null) _key.Dispose();
    }
}
