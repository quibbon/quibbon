using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Connections;

namespace Quibbon.Entrances;

/// <summary>
/// The first bytes of a connection that a web server on the same machine passes on without opening it: who the caller is (PROXY protocol, version 1 and 2).
/// Only what a web server writes for a caller over TCP is good. Everything else ends the connection.
/// </summary>
internal static class ProxyHeader
{
    /// <summary>The longest line of version 1, with its end.</summary>
    private const int LongestLine = 107;

    /// <summary>In version 2, the signature, the kind and the length come first. More than this can follow only when somebody plays with it.</summary>
    private const int Start = 16, LongestRest = 512;

    /// <summary>The web server writes it at once.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private static ReadOnlySpan<byte> Line => "PROXY TCP"u8;

    private static ReadOnlySpan<byte> Signature => "\r\n\r\n\0\r\nQUIT\n"u8;

    /// <summary>Takes the header off the connection, which then has the address of the real caller.</summary>
    /// <returns>False when the connection has to end, without an answer.</returns>
    public static async Task<bool> TakeAsync(ConnectionContext connection)
    {
        // Everybody else could claim to be anybody.
        if (connection.RemoteEndPoint is not IPEndPoint { Address: var from } || !IPAddress.IsLoopback(from)) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
        limit.CancelAfter(Patience);
        var input = connection.Transport.Input;
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(limit.Token);
                var caller = Read(read.Buffer.Slice(0, Math.Min(read.Buffer.Length, Start + LongestRest)).ToArray(), out var length);
                if (caller is not null)
                {
                    input.AdvanceTo(read.Buffer.GetPosition(length));
                    connection.RemoteEndPoint = caller;
                    return true;
                }

                input.AdvanceTo(read.Buffer.Start, read.Buffer.End);
                if (length < 0 || read.IsCompleted || read.IsCanceled) return false;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            return false;
        }
    }

    /// <param name="length">How long the header is. 0: it goes on. Less: this is none.</param>
    /// <returns>The caller, when the header is complete.</returns>
    internal static IPEndPoint? Read(ReadOnlySpan<byte> bytes, out int length)
    {
        length = 0;
        if (bytes.Length == 0) return null;
        var caller = bytes[0] == Signature[0] ? ReadBinary(bytes, ref length) : ReadLine(bytes, ref length);
        return caller is null ? null : new IPEndPoint(caller.Address.IsIPv4MappedToIPv6 ? caller.Address.MapToIPv4() : caller.Address, caller.Port);
    }

    private static bool StartsWith(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> expected) => bytes[..Math.Min(bytes.Length, expected.Length)].SequenceEqual(expected[..Math.Min(bytes.Length, expected.Length)]);

    private static IPEndPoint? ReadLine(ReadOnlySpan<byte> bytes, ref int length)
    {
        length = -1;
        if (!StartsWith(bytes, Line)) return null;
        var end = bytes[..Math.Min(bytes.Length, LongestLine)].IndexOf("\r\n"u8);
        if (end < 0)
        {
            if (bytes.Length < LongestLine) length = 0;
            return null;
        }

        var parts = Encoding.Latin1.GetString(bytes[..end]).Split(' ');
        var family = parts[1] switch { "TCP4" => AddressFamily.InterNetwork, "TCP6" => AddressFamily.InterNetworkV6, _ => AddressFamily.Unknown };
        if (parts.Length != 6 || AddressIn(parts[2], family) is not { } caller || AddressIn(parts[3], family) is null || PortIn(parts[4]) is not { } port || PortIn(parts[5]) is null) return null;
        length = end + 2;
        return new IPEndPoint(caller, port);
    }

    /// <summary>.NET also reads addresses such as 1, 0x7f.1 or [::1%2].</summary>
    private static IPAddress? AddressIn(string text, AddressFamily family) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == family && (family == AddressFamily.InterNetwork ? address.ToString() == text : text.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.')) ? address : null;

    private static int? PortIn(string text) => ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port.ToString(CultureInfo.InvariantCulture) == text ? port : null;

    private static IPEndPoint? ReadBinary(ReadOnlySpan<byte> bytes, ref int length)
    {
        length = -1;
        if (!StartsWith(bytes, Signature)) return null;
        // Version 2 for a caller. The other kind, LOCAL, is the web server itself, which has no business here.
        if (bytes.Length > 12 && bytes[12] != 0x21) return null;
        // TCP over IPv4 or IPv6.
        if (bytes.Length > 13 && bytes[13] is not (0x11 or 0x21)) return null;
        if (bytes.Length < Start)
        {
            length = 0;
            return null;
        }

        var size = bytes[13] == 0x11 ? 4 : 16;
        var (rest, addresses) = (BinaryPrimitives.ReadUInt16BigEndian(bytes[14..]), 2 * size + 4);
        if (rest < addresses || rest > LongestRest) return null;
        if (bytes.Length < Start + rest)
        {
            length = 0;
            return null;
        }

        // What a web server may add has a kind and a length each. It is not used, but it must fit.
        var more = bytes[(Start + addresses)..(Start + rest)];
        while (more.Length > 0)
        {
            if (more.Length < 3 || BinaryPrimitives.ReadUInt16BigEndian(more[1..]) is var one && more.Length < 3 + one) return null;
            more = more[(3 + one)..];
        }

        length = Start + rest;
        return new IPEndPoint(new IPAddress(bytes.Slice(Start, size)), BinaryPrimitives.ReadUInt16BigEndian(bytes[(Start + 2 * size)..]));
    }
}
