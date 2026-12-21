using System.Buffers.Binary;

namespace SyncBoard.Core.Protocol;

/// <summary>
/// Length-prefix framing for TCP:  [4-byte big-endian length][body].
/// TCP is a byte stream - one WriteAsync does NOT correspond to one ReadAsync - so the receiver
/// reads exactly 4 bytes, validates the length, then reads exactly that many bytes.
/// </summary>
public static class FrameCodec
{
    public const int HeaderSize = 4;

    /// <summary>Header + body in one buffer (a single write; also lets us broadcast the same bytes to many clients).</summary>
    public static byte[] BuildFrame(ReadOnlySpan<byte> body)
    {
        var frame = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    /// <summary>
    /// Reads one frame body. Returns null on a clean end-of-stream (peer closed between frames).
    /// Throws <see cref="InvalidDataException"/> for an invalid/oversized length and
    /// <see cref="EndOfStreamException"/> if the stream ends in the middle of a frame.
    /// </summary>
    public static async ValueTask<byte[]?> ReadFrameAsync(Stream stream, int maxBodyBytes, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        int got = await ReadAtLeastOrEofAsync(stream, header, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < HeaderSize) throw new EndOfStreamException("Stream ended inside a frame header.");

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > maxBodyBytes)
            throw new InvalidDataException($"Invalid frame length {length} (max {maxBodyBytes}).");

        var body = new byte[length];
        int read = await ReadAtLeastOrEofAsync(stream, body, ct).ConfigureAwait(false);
        if (read < length) throw new EndOfStreamException("Stream ended inside a frame body.");
        return body;
    }

    public static ValueTask WriteFrameAsync(Stream stream, byte[] prebuiltFrame, CancellationToken ct)
        => stream.WriteAsync(prebuiltFrame, ct);

    public static ValueTask WriteBodyAsync(Stream stream, ReadOnlySpan<byte> body, CancellationToken ct)
        => stream.WriteAsync(BuildFrame(body), ct);

    /// <summary>A single ReadAsync may return fewer bytes than requested: keep reading until the buffer is full or EOF.</summary>
    private static async ValueTask<int> ReadAtLeastOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (n == 0) break;
            offset += n;
        }
        return offset;
    }
}
