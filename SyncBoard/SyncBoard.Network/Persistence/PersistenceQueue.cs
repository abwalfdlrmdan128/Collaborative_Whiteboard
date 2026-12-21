using System.Threading.Channels;
using SyncBoard.Core.Entities;

namespace SyncBoard.Network.Persistence;

public readonly record struct PersistItem(DrawingOperation? Operation, BoardSnapshot? Snapshot);

/// <summary>
/// Committed operations are queued here (from inside the room lock - an O(1) non-blocking write) and written to the
/// database by a single background worker. Database latency therefore never slows down drawing, and because there is
/// exactly one writer reading a FIFO channel, a snapshot is always written AFTER the operations it contains.
/// </summary>
public sealed class PersistenceQueue
{
    private readonly Channel<PersistItem> _channel = Channel.CreateUnbounded<PersistItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    public ChannelReader<PersistItem> Reader => _channel.Reader;

    public void EnqueueOperation(DrawingOperation op) => _channel.Writer.TryWrite(new PersistItem(op, null));
    public void EnqueueSnapshot(BoardSnapshot snapshot) => _channel.Writer.TryWrite(new PersistItem(null, snapshot));
}
