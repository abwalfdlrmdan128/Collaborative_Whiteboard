using System.Net;
using System.Threading.Channels;

namespace SyncBoard.Network.UDP;

/// <summary>
/// Outgoing datagrams queue. The receive loop only ENQUEUES here (never sends), a dedicated task does the sending,
/// so the receive loop is never blocked. When the queue is full the OLDEST datagram is dropped: for cursor data a
/// stale position is worthless, which is exactly the behaviour we want from a lossy channel.
/// </summary>
public sealed class UdpOutbox
{
    private readonly Channel<(byte[] Data, IPEndPoint Target)> _channel = Channel.CreateBounded<(byte[], IPEndPoint)>(
        new BoundedChannelOptions(8192) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public ChannelReader<(byte[] Data, IPEndPoint Target)> Reader => _channel.Reader;
    public void Enqueue(byte[] data, IPEndPoint target) => _channel.Writer.TryWrite((data, target));
}
