using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Quibbon.Owners;

/// <summary>A passkey that this server trusts, because root wrote it down here. It has only the public key.</summary>
/// <param name="Id">The id that the device knows, in base64url.</param>
/// <param name="PublicKey">As SubjectPublicKeyInfo, in base64url.</param>
public sealed record OwnerKey(string Name, string Id, string PublicKey)
{
    private const int LongestName = 40, LongestPart = 2000;

    /// <summary>What somebody may sign who takes care of problems, but does not decide how the server is looked after. The names are those of the operations of a server.</summary>
    internal static readonly IReadOnlySet<string> ForApprovers = new HashSet<string>(StringComparer.Ordinal) { "Approve", "Decline", "Ignore", "BlockAttacker", "BlockRange", "Unblock", "Undo", "TestBackup" };

    /// <summary>It is one of <see cref="FleetSettings.Approvers"/>, and no owner.</summary>
    public bool OnlyApproves { get; init; }

    /// <param name="subject">Of a <see cref="Statement"/>: the operation, a colon, and the hash of the whole request.</param>
    public bool MaySign(string subject) => !OnlyApproves || (subject.Split(':', 2) is [var operation, _] && ForApprovers.Contains(operation));

    /// <summary>Everybody whose signature counts on this server.</summary>
    public static IReadOnlyList<OwnerKey> AllOf(FleetSettings fleet) =>
        !fleet.NeedsOwner ? [] : [.. fleet.Owners.Select(Parse).OfType<OwnerKey>(), .. fleet.Approvers.Select(Parse).OfType<OwnerKey>().Select(o => o with { OnlyApproves = true })];

    /// <summary>The line that the approval page shows, for the command on the server: <c>name=id.key</c>.</summary>
    /// <returns>Null when it is something else.</returns>
    public static OwnerKey? Parse(string line)
    {
        if (line.Trim().Split('=', 2) is not [{ Length: > 0 and <= LongestName } name, var rest] || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.')) return null;
        if (rest.Split('.') is not [{ Length: > 0 and <= LongestPart } id, { Length: > 0 and <= LongestPart } key] || !Base64Url.IsValid(id) || !Base64Url.IsValid(key)) return null;
        var owner = new OwnerKey(name, id, key);
        return owner.Verify([], []) is null ? null : owner;
    }

    /// <returns>Null when this is no key that can be used.</returns>
    internal bool? Verify(byte[] data, byte[] signature)
    {
        try
        {
            var key = Base64Url.DecodeFromChars(PublicKey);
            try
            {
                using var curve = ECDsa.Create();
                curve.ImportSubjectPublicKeyInfo(key, out var read);
                return read != key.Length || curve.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ? null
                    : curve.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }
            catch (CryptographicException)
            {
                // Windows Hello may use RSA.
                using var rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(key, out var read);
                return read != key.Length || rsa.KeySize < 2048 ? null : rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>The answer of a passkey, each part in base64url.</summary>
public sealed record OwnerSignature(string? Id, string? ClientData, string? AuthenticatorData, string? Signature);

/// <param name="Problem">Why it does not count, or empty.</param>
public sealed record OwnerAnswer(OwnerKey? Owner, string Problem = "");

/// <summary>
/// Checks on the server itself whether one of its owners signed a statement. It believes nobody on the way, not even the hub: it knows the keys, the one
/// address where a signature may be made, and the numbers that it gave out.
/// </summary>
/// <param name="page">The address of the approval page, such as <c>https://approve.example.com</c>. The browser writes the address into each signature.</param>
/// <param name="domain">For which the passkeys are made, such as <c>example.com</c>.</param>
public sealed class OwnerCheck(Uri page, string domain, Func<IReadOnlyList<OwnerKey>> owners, TimeProvider clock)
{
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private const int Random = 16, Time = 8, Seal = 32, LongestPart = 8000, MostSignatures = 50;
    private const byte IsPresent = 0x01, IsVerified = 0x04;

    private readonly string _origin = page.GetLeftPart(UriPartial.Authority);
    private readonly byte[] _domain = SHA256.HashData(Encoding.UTF8.GetBytes(domain));
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly Lock _lock = new();

    /// <summary>The numbers that were used, for as long as they would still be good.</summary>
    private readonly Dictionary<string, DateTimeOffset> _used = [];

    /// <summary>A number for one statement. Nothing is kept for it, so asking often fills nothing. After a restart, those from before are no longer good.</summary>
    public string Ask()
    {
        var number = new byte[Random + Time + Seal];
        RandomNumberGenerator.Fill(number.AsSpan(0, Random));
        BinaryPrimitives.WriteInt64BigEndian(number.AsSpan(Random), (clock.GetUtcNow() + Patience).ToUnixTimeMilliseconds());
        HMACSHA256.HashData(_key, number.AsSpan(0, Random + Time), number.AsSpan(Random + Time));
        return Base64Url.EncodeToString(number);
    }

    /// <param name="statement">As this server knows it, and not as somebody sent it. Only the number and the choice come from outside.</param>
    public OwnerAnswer Check(Statement statement, OwnerSignature answer)
    {
        if (UntilOf(statement.Number) is not { } until || until < clock.GetUtcNow()) return No("It took too long, or this server did not ask.");
        if (owners().FirstOrDefault(o => o.Id == answer.Id) is not { } owner) return No("This server does not know the passkey.");
        if (!owner.MaySign(statement.Subject)) return No("With this passkey, you can approve and decline fixes on this server. Everything else is for its owners.");
        if (ProblemOf(owner, statement.Challenge(), answer) is { } problem) return No(problem);
        // Last, so that only a good signature can use up a number.
        return Use(statement.Number, until) ? new OwnerAnswer(owner) : No("This signature was used already.");
    }

    /// <summary>A list needs no number of this server and does not end, because its own number only goes up. So it can wait for a server that is away.</summary>
    /// <param name="now">Whose signature counts at the moment.</param>
    /// <returns>The owner who signed it.</returns>
    public OwnerAnswer Check(SignedPeople people, IReadOnlyList<OwnerKey> now)
    {
        var problem = "No owner that this server knows signed the list.";
        foreach (var signature in people.Signatures.Take(MostSignatures))
        {
            if (now.FirstOrDefault(o => !o.OnlyApproves && o.Id == signature.Answer.Id) is not { } owner) continue;
            if (ProblemOf(owner, people.List.Challenge(signature.Number), signature.Answer) is not { } wrong) return new OwnerAnswer(owner);
            problem = wrong;
        }

        return No(problem);
    }

    /// <returns>Why the owner did not sign exactly this, on the one page and with a look at who is there. Null when all is well.</returns>
    private string? ProblemOf(OwnerKey owner, byte[] challenge, OwnerSignature answer)
    {
        if (Decode(answer.ClientData) is not { } client || Decode(answer.AuthenticatorData) is not { } device || Decode(answer.Signature) is not { } signature) return "The answer is not complete.";
        if (!IsFor(client, challenge, out var problem)) return problem;
        // 32 bytes for the domain, one with flags, four for a counter that most passkeys leave at 0.
        if (device.Length < 37 || !device.AsSpan(0, 32).SequenceEqual(_domain)) return "The passkey was used for another domain.";
        if ((device[32] & (IsPresent | IsVerified)) != (IsPresent | IsVerified)) return "The device did not check who is there.";
        return owner.Verify([.. device, .. SHA256.HashData(client)], signature) == true ? null : "The signature is wrong.";
    }

    private static OwnerAnswer No(string problem) => new(null, problem);

    private bool IsFor(byte[] client, byte[] challenge, out string problem)
    {
        problem = "The answer cannot be read.";
        try
        {
            using var json = JsonDocument.Parse(client);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Value("type") != "webauthn.get") return false;
            problem = "It was signed on another page.";
            if (Value("origin") != _origin || root.TryGetProperty("topOrigin", out _) || (root.TryGetProperty("crossOrigin", out var crossed) && crossed.ValueKind != JsonValueKind.False)) return false;
            problem = "Something else was signed than what this server would do.";
            return Value("challenge") == Base64Url.EncodeToString(challenge);

            string? Value(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        // The second one: a text in it is no valid UTF-8.
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static byte[]? Decode(string? text) => text is { Length: > 0 and <= LongestPart } && Base64Url.IsValid(text) ? Base64Url.DecodeFromChars(text) : null;

    /// <returns>Null when the number is not from here.</returns>
    private DateTimeOffset? UntilOf(string number)
    {
        if (Decode(number) is not { Length: Random + Time + Seal } bytes) return null;
        // Another spelling of the same number would count as a new one.
        if (Base64Url.EncodeToString(bytes) != number) return null;
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_key, bytes.AsSpan(0, Random + Time)), bytes.AsSpan(Random + Time))
            ? DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(Random))) : null;
    }

    private bool Use(string number, DateTimeOffset until)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _used.Where(u => u.Value < now).Select(u => u.Key).ToList()) _used.Remove(old);
            return until >= now && _used.TryAdd(number, until);
        }
    }
}
