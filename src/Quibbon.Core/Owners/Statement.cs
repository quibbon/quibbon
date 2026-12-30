using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Quibbon.Owners;

/// <summary>
/// What an owner signs. The server fills it in from what it knows itself, and the approval page from what it shows. Only when both are the same does the
/// signature fit, so whoever passes messages between them cannot show one thing and have another one signed.
/// </summary>
/// <param name="Server">The id of the key of the server.</param>
/// <param name="Machine">What the server calls itself, because people know it by that.</param>
/// <param name="Number">From <see cref="OwnerCheck.Ask"/>. It is good once.</param>
/// <param name="Subject">What it is about, such as the problem and the proposal. The same text can be proposed for two problems.</param>
/// <param name="Choice">Such as <c>approve</c>.</param>
/// <param name="Text">Exactly what will be done.</param>
public sealed record Statement(string Server, string Machine, string Number, string Subject, string Choice, string Text)
{
    private const string Kind = "quibbon-statement-1";

    /// <summary>The challenge for the passkey. The length stands before each part, so that no text can look like the beginning of the next part. <c>approve/approve.js</c> does the same.</summary>
    public byte[] Challenge() => Hash(Kind, Server, Machine, Number, Subject, Choice, Text);

    /// <param name="parts">The first one says what kind of thing it is, so that a signature for one kind is worth nothing for another.</param>
    internal static byte[] Hash(params ReadOnlySpan<string> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            hash.AppendData(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{bytes.Length}:")));
            hash.AppendData(bytes);
        }

        return hash.GetHashAndReset();
    }
}
