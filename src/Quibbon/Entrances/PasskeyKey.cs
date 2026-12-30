using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace Quibbon.Entrances;

/// <summary>Turns the public key of a passkey from the form in which a device gives it (COSE) into the one that servers check signatures with.</summary>
public static class PasskeyKey
{
    /// <summary>The two kinds that <see cref="Owners.OwnerCheck"/> knows: P-256, and RSA for Windows Hello.</summary>
    internal const int Es256 = -7, Rs256 = -257;

    /// <returns>SubjectPublicKeyInfo in base64url, or null when it is a key of another kind.</returns>
    public static string? ToLine(byte[] cose)
    {
        try
        {
            return Read(cose) is { } parts && Of(parts) is { } key ? Base64Url.EncodeToString(key) : null;
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private static byte[]? Of(Dictionary<int, object> parts)
    {
        object? Part(int label) => parts.GetValueOrDefault(label);
        if ((Part(1), Part(3), Part(-1), Part(-2), Part(-3)) is (2, Es256, 1, byte[] { Length: 32 } x, byte[] { Length: 32 } y))
        {
            using var curve = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
            return curve.ExportSubjectPublicKeyInfo();
        }

        if ((Part(1), Part(3), Part(-1), Part(-2)) is not (3, Rs256, byte[] modulus, byte[] exponent)) return null;
        using var rsa = RSA.Create(new RSAParameters { Modulus = modulus, Exponent = exponent });
        return rsa.ExportSubjectPublicKeyInfo();
    }

    /// <summary>A map from small numbers to numbers or bytes. That is all there is in such a key, and anything else ends it.</summary>
    private static Dictionary<int, object>? Read(ReadOnlySpan<byte> data)
    {
        if (Head(ref data) is not (5, var count) || count > 10) return null;
        var parts = new Dictionary<int, object>();
        for (var i = 0; i < count; i++)
        {
            if (Number(ref data) is not { } label) return null;
            object? value;
            if (data.Length > 0 && data[0] >> 5 == 2)
            {
                if (Head(ref data) is not (_, var length) || length > data.Length) return null;
                value = data[..length].ToArray();
                data = data[length..];
            }
            else
            {
                value = Number(ref data);
            }

            if (value is null || !parts.TryAdd(label, value)) return null;
        }

        return data.IsEmpty ? parts : null;
    }

    private static int? Number(ref ReadOnlySpan<byte> data) => Head(ref data) switch
    {
        (0, var value) => value,
        (1, var value) => -1 - value,
        _ => null,
    };

    private static (int Kind, int Value)? Head(ref ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return null;
        var (kind, small) = (data[0] >> 5, data[0] & 31);
        var more = small switch { < 24 => 0, 24 => 1, 25 => 2, _ => -1 };
        if (more < 0 || data.Length < 1 + more) return null;
        var value = more switch { 0 => small, 1 => data[1], _ => BinaryPrimitives.ReadUInt16BigEndian(data[1..]) };
        data = data[(1 + more)..];
        return (kind, value);
    }
}
