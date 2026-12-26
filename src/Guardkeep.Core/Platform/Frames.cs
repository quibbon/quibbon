using System.Buffers.Binary;
using System.Text.Json;

namespace Guardkeep.Platform;

/// <summary>Messages on a stream, each as its length and then JSON.</summary>
public static class Frames
{
    /// <summary>The evidence of a long investigation fits many times.</summary>
    private const int MaxMessage = 8 * 1024 * 1024;

    public static async Task WriteAsync<T>(Stream stream, T message, JsonSerializerOptions? options, CancellationToken cancellation)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, options);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        await stream.WriteAsync(frame, cancellation);
        await stream.FlushAsync(cancellation);
    }

    /// <param name="longestSilence">How long the other side may send nothing at all.</param>
    /// <exception cref="IOException">The other side hung up, or was silent for too long.</exception>
    /// <exception cref="JsonException">This is not a message.</exception>
    public static async Task<T> ReadAsync<T>(Stream stream, JsonSerializerOptions? options, TimeSpan longestSilence, CancellationToken cancellation)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(await ReadBytesAsync(stream, 4, longestSilence, cancellation));
        if (length is < 2 or > MaxMessage) throw new JsonException($"A message of {length} bytes is not accepted.");
        return JsonSerializer.Deserialize<T>(await ReadBytesAsync(stream, length, longestSilence, cancellation), options) ?? throw new JsonException("The message is empty.");
    }

    private static async Task<byte[]> ReadBytesAsync(Stream stream, int count, TimeSpan longestSilence, CancellationToken cancellation)
    {
        var bytes = new byte[count];
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        for (var read = 0; read < count;)
        {
            silence.CancelAfter(longestSilence);
            try
            {
                var some = await stream.ReadAsync(bytes.AsMemory(read), silence.Token);
                if (some == 0) throw new EndOfStreamException("The other side closed the connection.");
                read += some;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new IOException("The other side does not answer any more.");
            }
        }

        return bytes;
    }
}
