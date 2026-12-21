using Microsoft.EntityFrameworkCore;
using SyncBoard.Core.Entities;
using SyncBoard.Core.Interfaces;
using SyncBoard.Infrastructure.Data;

namespace SyncBoard.Infrastructure.Repositories;

/// <summary>EF Core implementation of <see cref="IBoardStore"/>: the ordered operation log + snapshots.</summary>
public sealed class BoardStore : IBoardStore
{
    private const int SnapshotsToKeep = 3;
    private readonly IDbContextFactory<SyncBoardDbContext> _factory;

    public BoardStore(IDbContextFactory<SyncBoardDbContext> factory) => _factory = factory;

    public async Task AppendOperationsAsync(IReadOnlyList<DrawingOperation> operations, CancellationToken ct = default)
    {
        if (operations.Count == 0) return;
        await using var db = await _factory.CreateDbContextAsync(ct);

        // Idempotent: if a previous attempt already stored some of these (e.g. the commit succeeded but the ack was lost),
        // skip them instead of violating the unique (RoomId, SequenceNumber) index forever.
        foreach (var group in operations.GroupBy(o => o.RoomId))
        {
            var roomId = group.Key;
            var sequences = group.Select(o => o.SequenceNumber).ToList();
            var existing = await db.DrawingOperations
                .Where(o => o.RoomId == roomId && sequences.Contains(o.SequenceNumber))
                .Select(o => o.SequenceNumber)
                .ToListAsync(ct);
            var known = existing.ToHashSet();
            db.DrawingOperations.AddRange(group.Where(o => !known.Contains(o.SequenceNumber)));
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveSnapshotAsync(BoardSnapshot snapshot, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        db.BoardSnapshots.Add(snapshot);
        await db.SaveChangesAsync(ct);

        // Keep only the newest few snapshots of this room.
        var keep = await db.BoardSnapshots.Where(s => s.RoomId == snapshot.RoomId)
            .OrderByDescending(s => s.LastSequenceNumber).Select(s => s.Id).Take(SnapshotsToKeep).ToListAsync(ct);
        await db.BoardSnapshots.Where(s => s.RoomId == snapshot.RoomId && !keep.Contains(s.Id)).ExecuteDeleteAsync(ct);
    }

    public async Task<BoardSnapshot?> GetLatestSnapshotAsync(Guid roomId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.BoardSnapshots.AsNoTracking()
            .Where(s => s.RoomId == roomId)
            .OrderByDescending(s => s.LastSequenceNumber)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<DrawingOperation>> GetOperationsAfterAsync(Guid roomId, long afterSequence, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.DrawingOperations.AsNoTracking()
            .Where(o => o.RoomId == roomId && o.SequenceNumber > afterSequence)
            .OrderBy(o => o.SequenceNumber)
            .ToListAsync(ct);
    }
}
