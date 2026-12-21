using SyncBoard.Core.Entities;

namespace SyncBoard.Core.Interfaces;

/// <summary>Persistence of the ordered operation log and periodic board snapshots.</summary>
public interface IBoardStore
{
    Task AppendOperationsAsync(IReadOnlyList<DrawingOperation> operations, CancellationToken ct = default);
    Task SaveSnapshotAsync(BoardSnapshot snapshot, CancellationToken ct = default);
    Task<BoardSnapshot?> GetLatestSnapshotAsync(Guid roomId, CancellationToken ct = default);
    /// <summary>Operations with SequenceNumber &gt; afterSequence, ordered by SequenceNumber.</summary>
    Task<IReadOnlyList<DrawingOperation>> GetOperationsAfterAsync(Guid roomId, long afterSequence, CancellationToken ct = default);
}
