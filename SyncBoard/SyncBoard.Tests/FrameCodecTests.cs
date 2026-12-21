using System.Buffers.Binary;
using System.Text;
using SyncBoard.Core.Protocol;
using Xunit;

namespace SyncBoard.Tests;

public sealed class FrameCodecTests
{
    [Fact]
    public async Task RoundTrip_SingleFrame_PreservesPayload()
    {
        var body = Encoding.UTF8.GetBytes("{\"type\":\"DrawStroke\",\"points\":[1,2,3,4]}");
        using var ms = new MemoryStream();
        await FrameCodec.WriteBodyAsync(ms, body, CancellationToken.None);
        ms.Position = 0;

        var read = await FrameCodec.ReadFrameAsync(ms, maxBodyBytes: 1024, CancellationToken.None);
        Assert.Equal(body, read);
    }

    [Fact]
    public async Task ReadFrame_FragmentedOneByteAtATime_ReassemblesCompletely()
    {
        // Simulates TCP byte-stream fragmentation where every ReadAsync returns a single byte.
        var payload = Encoding.UTF8.GetBytes("{\"hello\":\"fragmented-tcp-stream\"}");
        var frame = FrameCodec.BuildFrame(payload);
        using var stream = new ChunkedReadStream(frame, maxBytesPerRead: 1);

        var read = await FrameCodec.ReadFrameAsync(stream, maxBodyBytes: 1024, CancellationToken.None);
        Assert.Equal(payload, read);
        Assert.Null(await FrameCodec.ReadFrameAsync(stream, maxBodyBytes: 1024, CancellationToken.None));
    }

    [Fact]
    public async Task ReadFrame_MultipleCoalescedFramesInOneBuffer_ReadsSequentially()
    {
        // Simulates TCP coalescing (Nagle / kernel buffering) putting multiple frames in one read.
        var m1 = Encoding.UTF8.GetBytes("frame-one");
        var m2 = Encoding.UTF8.GetBytes("frame-two-longer-payload");
        var m3 = Encoding.UTF8.GetBytes("frame-three");

        using var ms = new MemoryStream();
        await FrameCodec.WriteFrameAsync(ms, FrameCodec.BuildFrame(m1), CancellationToken.None);
        await FrameCodec.WriteFrameAsync(ms, FrameCodec.BuildFrame(m2), CancellationToken.None);
        await FrameCodec.WriteFrameAsync(ms, FrameCodec.BuildFrame(m3), CancellationToken.None);
        ms.Position = 0;

        Assert.Equal(m1, await FrameCodec.ReadFrameAsync(ms, 1024, CancellationToken.None));
        Assert.Equal(m2, await FrameCodec.ReadFrameAsync(ms, 1024, CancellationToken.None));
        Assert.Equal(m3, await FrameCodec.ReadFrameAsync(ms, 1024, CancellationToken.None));
        Assert.Null(await FrameCodec.ReadFrameAsync(ms, 1024, CancellationToken.None));
    }

    [Fact]
    public async Task ReadFrame_CleanEofBetweenFrames_ReturnsNull()
    {
        using var ms = new MemoryStream();
        Assert.Null(await FrameCodec.ReadFrameAsync(ms, 1024, CancellationToken.None));
    }

    [Fact]
    public async Task ReadFrame_TruncatedHeader_ThrowsEndOfStream()
    {
        using var ms = new MemoryStream(new byte[] { 0x00, 0x01 });
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            FrameCodec.ReadFrameAsync(ms, 1024, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReadFrame_TruncatedBody_ThrowsEndOfStream()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, 50);
        using var ms = new MemoryStream();
        ms.Write(header);
        ms.Write(new byte[10]); // claims 50 bytes, only 10 present
        ms.Position = 0;

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            FrameCodec.ReadFrameAsync(ms, 1024, CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1025)]
    public async Task ReadFrame_InvalidOrOversizedLength_ThrowsInvalidData(int declaredLength)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, declaredLength);
        using var ms = new MemoryStream(header);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FrameCodec.ReadFrameAsync(ms, maxBodyBytes: 1024, CancellationToken.None).AsTask());
    }

    private sealed class ChunkedReadStream(byte[] data, int maxBytesPerRead) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, maxBytesPerRead), data.Length - _pos);
            if (take <= 0) return 0;
            Array.Copy(data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int take = Math.Min(Math.Min(buffer.Length, maxBytesPerRead), data.Length - _pos);
            if (take <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_pos, take).CopyTo(buffer.Span);
            _pos += take;
            return ValueTask.FromResult(take);
        }
    }
}
