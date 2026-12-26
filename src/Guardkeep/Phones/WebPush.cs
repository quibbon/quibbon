using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Guardkeep.Phones;

/// <summary>
/// Sends messages to browsers (RFC 8030), encrypted for the one browser that gets them (RFC 8291), so that the service of its maker in
/// between cannot read them. Each is signed with a key of this Guardkeep (RFC 8292).
/// </summary>
public sealed class WebPush(ECDsa key, HttpClient http, string subject, TimeProvider clock)
{
    private const int MaxText = 3000;

    /// <summary>The services of the browser makers. A phone names its address itself, and must not be able to send the hub anywhere else.</summary>
    private static readonly string[] Services = ["fcm.googleapis.com", "jmt17.google.com", "updates.push.services.mozilla.com", ".push.apple.com", ".notify.windows.com"];

    public string PublicKey => Base64Url.EncodeToString(Point(key.ExportParameters(false)));

    public static ECDsa LoadOrCreateKey(string path)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path)) key.ImportFromPem(File.ReadAllText(path));
        else
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new StreamWriter(path, options);
            file.Write(key.ExportPkcs8PrivateKeyPem());
        }

        return key;
    }

    public static bool IsValid(PushAddress address)
    {
        try
        {
            if (Base64Url.DecodeFromChars(address.Auth).Length != 16 || address.Endpoint.Length > 1000) return false;
            using var _ = Import(Base64Url.DecodeFromChars(address.P256dh));
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }

        return Uri.TryCreate(address.Endpoint, UriKind.Absolute, out var url) && url is { Scheme: "https", IsDefaultPort: true, UserInfo: "" }
            && Services.Any(s => s[0] == '.' ? url.Host.EndsWith(s, StringComparison.OrdinalIgnoreCase) : url.Host.Equals(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <returns>False when the browser no longer takes messages there.</returns>
    /// <exception cref="IOException">It was not delivered.</exception>
    public async Task<bool> SendAsync(PushAddress address, string text, bool urgent, CancellationToken cancellation)
    {
        var url = new Uri(address.Endpoint);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(Encrypt(address, Encoding.UTF8.GetBytes(text))) };
        request.Content.Headers.ContentEncoding.Add("aes128gcm");
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("TTL", "86400");
        request.Headers.TryAddWithoutValidation("Urgency", urgent ? "high" : "normal");
        request.Headers.TryAddWithoutValidation("Authorization", $"vapid t={Token(url)}, k={PublicKey}");
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return false;
            if (!response.IsSuccessStatusCode) throw new IOException($"{url.Host} answered with status {(int)response.StatusCode}.");
            return true;
        }
        catch (HttpRequestException e)
        {
            throw new IOException($"{url.Host} cannot be reached: {e.HttpRequestError}.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException($"{url.Host} did not answer in time.");
        }
    }

    private string Token(Uri url)
    {
        static string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var text = $"{Part(new { typ = "JWT", alg = "ES256" })}.{Part(new { aud = url.GetLeftPart(UriPartial.Authority), exp = clock.GetUtcNow().AddHours(12).ToUnixTimeSeconds(), sub = subject })}";
        return $"{text}.{Base64Url.EncodeToString(key.SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256))}";
    }

    internal static byte[] Encrypt(PushAddress address, byte[] text)
    {
        using var mine = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(address, text, mine, RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>With the key and the salt of the example in RFC 8291, a test compares the result.</summary>
    internal static byte[] Encrypt(PushAddress address, byte[] text, ECDiffieHellman mine, byte[] salt)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(text.Length, MaxText);
        var theirs = Base64Url.DecodeFromChars(address.P256dh);
        var own = Point(mine.ExportParameters(false));
        using var other = Import(theirs);
        var shared = mine.DeriveRawSecretAgreement(other.PublicKey);
        var secret = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, Base64Url.DecodeFromChars(address.Auth), [.. "WebPush: info\0"u8, .. theirs, .. own]);
        var contentKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        // Salt, size of a record, length of the key, key, and one record that ends with a 2, which marks the last one.
        var header = new byte[16 + 4 + 1 + 65];
        salt.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), 4096);
        header[20] = 65;
        own.CopyTo(header, 21);
        byte[] plain = [.. text, 2];
        var (cipher, tag) = (new byte[plain.Length], new byte[16]);
        using var aes = new AesGcm(contentKey, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return [.. header, .. cipher, .. tag];
    }

    private static byte[] Point(ECParameters key) => [4, .. key.Q.X!, .. key.Q.Y!];

    private static ECDiffieHellman Import(byte[] point) => point is [4, ..] && point.Length == 65
        ? ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = { X = point[1..33], Y = point[33..] } })
        : throw new CryptographicException("This is not a point on the curve.");
}
