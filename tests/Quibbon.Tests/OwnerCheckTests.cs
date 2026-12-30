using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Quibbon.Owners;

namespace Quibbon.Tests;

/// <summary>A server believes only a signature of its own owners, for exactly what it would do.</summary>
public class OwnerCheckTests
{
    private const string Page = "https://approve.example.com", Domain = "example.com";
    private const byte Verified = 0x05;

    private readonly FakeClock _clock = new();
    private ECDsa _key = null!;
    private OwnerKey _owner = null!;
    private List<OwnerKey> _owners = null!;
    private OwnerCheck _check = null!;

    [SetUp]
    public void SetUp()
    {
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _owner = OwnerKey.Parse($"anna={Encode([1, 2, 3])}.{Encode(_key.ExportSubjectPublicKeyInfo())}")!;
        _owners = [_owner];
        _check = NewCheck();
    }

    [TearDown]
    public void TearDown() => _key.Dispose();

    private OwnerCheck NewCheck() => new(new Uri(Page), Domain, () => _owners, _clock);

    private Statement Restart() => new(new string('a', 64), "shop", _check.Ask(), "incident/proposal", "approve", "Restart the service nginx.");

    private static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);

    private static string Client(Statement statement, string type = "webauthn.get", string origin = Page, string more = "") =>
        $$"""{"type":"{{type}}","challenge":"{{Encode(statement.Challenge())}}","origin":"{{origin}}"{{more}}}""";

    private OwnerSignature Sign(Statement statement, string? client = null, string domain = Domain, byte flags = Verified, Func<byte[], byte[]>? sign = null)
    {
        var data = Encoding.UTF8.GetBytes(client ?? Client(statement));
        byte[] device = [.. SHA256.HashData(Encoding.UTF8.GetBytes(domain)), flags, 0, 0, 0, 0];
        byte[] all = [.. device, .. SHA256.HashData(data)];
        return new OwnerSignature(_owner.Id, Encode(data), Encode(device), Encode(sign?.Invoke(all) ?? _key.SignData(all, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
    }

    private void Refuses(Statement statement, OwnerSignature signature, string problem)
    {
        var answer = _check.Check(statement, signature);
        Assert.Multiple(() =>
        {
            Assert.That(answer.Owner, Is.Null);
            Assert.That(answer.Problem, Does.Contain(problem));
        });
    }

    [Test]
    public void AnOwnerIsAcceptedOnce()
    {
        var statement = Restart();
        var signature = Sign(statement);
        Assert.That(_check.Check(statement, signature), Is.EqualTo(new OwnerAnswer(_owner)));
        Refuses(statement, signature, "used already");
    }

    [Test]
    public void ASignatureIsForEachPartOfTheStatement()
    {
        var statement = Restart();
        var signature = Sign(statement);
        foreach (var other in new[]
        {
            statement with { Server = new string('b', 64) }, statement with { Machine = "shop2" }, statement with { Number = _check.Ask() }, statement with { Subject = "incident/other" },
            statement with { Choice = "decline" }, statement with { Text = "Restart the service nginx. " },
            // The same letters, but the border between two parts is elsewhere.
            statement with { Machine = "shopi", Subject = "ncident/proposal" },
        }) Refuses(other, signature, "Something else was signed");
        // None of that used up the number.
        Assert.That(_check.Check(statement, signature).Owner, Is.EqualTo(_owner));
    }

    [TestCase("https://app.example.com")]
    [TestCase("https://example.com")]
    [TestCase("https://approve.example.com:444")]
    [TestCase("http://approve.example.com")]
    [TestCase("https://approve.example.com.evil.test")]
    public void OnlyTheApprovalPageCounts(string origin)
    {
        var statement = Restart();
        Refuses(statement, Sign(statement, Client(statement, origin: origin)), "another page");
    }

    [TestCase(",\"crossOrigin\":true")]
    [TestCase(",\"topOrigin\":\"https://app.example.com\"")]
    public void NotInsideAnotherPage(string more)
    {
        var statement = Restart();
        Refuses(statement, Sign(statement, Client(statement, more: more)), "another page");
    }

    [Test]
    public void OtherAnswersAreRefused()
    {
        var statement = Restart();
        var good = Sign(statement);
        Refuses(statement, Sign(statement, Client(statement, type: "webauthn.create")), "cannot be read");
        foreach (var client in new[] { "", "[]", "{", "null", "{\"type\":5}" }) Refuses(statement, Sign(statement, client), client.Length == 0 ? "not complete" : "cannot be read");
        Refuses(statement, Sign(statement, domain: "app.example.com"), "another domain");
        foreach (var flags in new byte[] { 0, 1, 4 }) Refuses(statement, Sign(statement, flags: flags), "who is there");
        Refuses(statement, good with { AuthenticatorData = Encode(new byte[36]) }, "another domain");
        foreach (var part in new[] { null, "", "!", "a", new string('a', 8001) })
        {
            Refuses(statement, good with { ClientData = part }, "");
            Refuses(statement, good with { AuthenticatorData = part }, "");
            Refuses(statement, good with { Signature = part }, "");
        }

        foreach (var id in new[] { null, "", Encode([9]) }) Refuses(statement, good with { Id = id }, "does not know the passkey");
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Refuses(statement, Sign(statement, sign: d => stranger.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)), "signature is wrong");
        Assert.That(_check.Check(statement, good).Owner, Is.Not.Null);
    }

    [Test]
    public void ANumberIsFromThisServerAndForTwoMinutes()
    {
        var statement = Restart();
        var signature = Sign(statement);
        _clock.Now += OwnerCheck.Patience;
        Assert.That(_check.Check(statement, signature).Owner, Is.Not.Null);
        _clock.Now += TimeSpan.FromMilliseconds(1);
        Refuses(statement, signature, "too long");

        // As from another server, or this one before a restart.
        var others = Restart() with { Number = NewCheck().Ask() };
        Refuses(others, Sign(others), "did not ask");
        foreach (var number in new[] { "", "x", "!!", Encode(new byte[56]), Restart().Number + "=", Restart().Number + "A" })
        {
            var made = Restart() with { Number = number };
            Refuses(made, Sign(made), "did not ask");
        }
    }

    [Test]
    public void ARemovedOwnerIsOutAtOnce()
    {
        var statement = Restart();
        _owners.Clear();
        Refuses(statement, Sign(statement), "does not know the passkey");
    }

    [Test]
    public void OnlyOneOfManyAtTheSameMoment()
    {
        var statement = Restart();
        var signature = Sign(statement);
        var accepted = 0;
        Parallel.For(0, 64, _ =>
        {
            if (_check.Check(statement, signature).Owner is not null) Interlocked.Increment(ref accepted);
        });
        Assert.That(accepted, Is.EqualTo(1));
    }

    [Test]
    public void WindowsHelloMayUseRsa()
    {
        using var rsa = RSA.Create(2048);
        _owner = OwnerKey.Parse($"pc={Encode([4])}.{Encode(rsa.ExportSubjectPublicKeyInfo())}")!;
        _owners.Add(_owner);
        var statement = Restart();
        Refuses(statement, Sign(statement), "signature is wrong");
        Assert.That(_check.Check(statement, Sign(statement, sign: d => rsa.SignData(d, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))).Owner, Is.EqualTo(_owner));
    }

    [Test]
    public void OnlyTheLineOfAKeyIsRead()
    {
        using var small = RSA.Create(1024);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var key = Encode(_key.ExportSubjectPublicKeyInfo());
        foreach (var line in new[]
        {
            "", "anna", "anna=", $"anna=AQ", $"=AQ.{key}", $"Anna=AQ.{key}", $"an na=AQ.{key}", $"anna=A!.{key}", $"anna=AQ.{key}.x", $"anna=.{key}", "anna=AQ.AQID", $"anna=AQ.{key}AAAA", $"{new string('a', 41)}=AQ.{key}",
            $"anna=AQ.{Encode(small.ExportSubjectPublicKeyInfo())}", $"anna=AQ.{Encode(other.ExportSubjectPublicKeyInfo())}",
        }) Assert.That(OwnerKey.Parse(line), Is.Null, line);
        Assert.That(OwnerKey.Parse($" anna=AQ.{key}\n"), Is.EqualTo(new OwnerKey("anna", "AQ", key)));
    }

    /// <summary>The browser test shows that the page comes to the same. This keeps both from changing together without anybody noticing.</summary>
    [Test]
    public void TheChallengeStaysTheSame()
    {
        var text = "19:quibbon-statement-11:s5:m\u00fcll1:n0:7:approve3:a\nb";
        Assert.That(new Statement("s", "m\u00fcll", "n", "", "approve", "a\nb").Challenge(), Is.EqualTo(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
    }
}
