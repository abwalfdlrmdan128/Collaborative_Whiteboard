using System.Text.Json;
using SyncBoard.Core.Board;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Protocol;
using Xunit;

namespace SyncBoard.Tests;

public sealed class RoomBoardStateTests
{
    private static JsonElement LinePayload(double x0 = 0, double y0 = 0, double x1 = 10, double y1 = 10)
        => ProtocolJson.ToElement(new { startX = x0, startY = y0, endX = x1, endY = y1, color = "#1f2937", lineWidth = 4 });

    [Fact]
    public void Commit_AssignsMonotonicGapFreeSequences()
    {
        var board = new RoomBoardState();
        var u1 = Guid.NewGuid();
        var u2 = Guid.NewGuid();

        var r1 = board.Commit(u1, MessageType.DrawLine, "msg-00000001", LinePayload(), DateTime.UtcNow);
        var r2 = board.Commit(u2, MessageType.DrawLine, "msg-00000002", LinePayload(5, 5, 20, 20), DateTime.UtcNow);

        Assert.Equal(CommitStatus.Committed, r1.Status);
        Assert.Equal(CommitStatus.Committed, r2.Status);
        Assert.Equal(1, r1.Sequence);
        Assert.Equal(2, r2.Sequence);
        Assert.Equal(2, board.LastSequence);
        Assert.Equal(2, board.Ops.Count);
    }

    [Fact]
    public void Commit_NonDrawingOperation_IsRejected()
    {
        var board = new RoomBoardState();
        var r = board.Commit(Guid.NewGuid(), MessageType.Ping, "msg-00000001", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Rejected, r.Status);
        Assert.Equal(0, board.LastSequence);
    }

    [Fact]
    public void UndoRedo_PerUserIsolation_UsersNeverUndoEachOthersWork()
    {
        var board = new RoomBoardState();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();

        var a1 = board.Commit(alice, MessageType.DrawLine, "alice-op-01", LinePayload(), DateTime.UtcNow);
        var b1 = board.Commit(bob, MessageType.DrawLine, "bob-op-0001", LinePayload(), DateTime.UtcNow);
        var a2 = board.Commit(alice, MessageType.DrawLine, "alice-op-02", LinePayload(), DateTime.UtcNow);

        // Bob presses Undo -> must deactivate only b1 (seq 2), leaving Alice's a1 & a2 active.
        var bobUndo = board.Commit(bob, MessageType.Undo, "bob-undo-01", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Committed, bobUndo.Status);
        Assert.True(board.Ops.Single(o => o.Sequence == a1.Sequence).Active);
        Assert.False(board.Ops.Single(o => o.Sequence == b1.Sequence).Active);
        Assert.True(board.Ops.Single(o => o.Sequence == a2.Sequence).Active);

        // Bob presses Undo again -> nothing left for Bob, rejected!
        var bobUndo2 = board.Commit(bob, MessageType.Undo, "bob-undo-02", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Rejected, bobUndo2.Status);

        // Bob presses Redo -> restores b1.
        var bobRedo = board.Commit(bob, MessageType.Redo, "bob-redo-01", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Committed, bobRedo.Status);
        Assert.True(board.Ops.Single(o => o.Sequence == b1.Sequence).Active);
    }

    [Fact]
    public void UndoRedo_NewDrawClearsRedoStack()
    {
        var board = new RoomBoardState();
        var user = Guid.NewGuid();

        board.Commit(user, MessageType.DrawLine, "op-00000001", LinePayload(), DateTime.UtcNow);
        Assert.Equal(CommitStatus.Committed, board.Commit(user, MessageType.Undo, "op-00000002", default, DateTime.UtcNow).Status);
        board.Commit(user, MessageType.DrawLine, "op-00000003", LinePayload(), DateTime.UtcNow);

        var redo = board.Commit(user, MessageType.Redo, "op-00000004", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Rejected, redo.Status);
    }

    [Fact]
    public void ClearBoard_IsUndoableAndRedoable()
    {
        var board = new RoomBoardState();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();

        board.Commit(alice, MessageType.DrawLine, "alice-op-01", LinePayload(), DateTime.UtcNow);
        board.Commit(bob, MessageType.DrawLine, "bob-op-0001", LinePayload(), DateTime.UtcNow);

        var clear = board.Commit(alice, MessageType.ClearBoard, "alice-clr-1", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Committed, clear.Status);
        Assert.All(board.Ops, o => Assert.False(o.Active));

        // Clearing an already empty board is rejected.
        var clearAgain = board.Commit(bob, MessageType.ClearBoard, "bob-clr-001", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Rejected, clearAgain.Status);

        // Alice undoes the clear -> both Alice's and Bob's elements return.
        Assert.Equal(CommitStatus.Committed, board.Commit(alice, MessageType.Undo, "alice-und-1", default, DateTime.UtcNow).Status);
        Assert.All(board.Ops, o => Assert.True(o.Active));

        // Alice redoes the clear -> cleared again.
        Assert.Equal(CommitStatus.Committed, board.Commit(alice, MessageType.Redo, "alice-red-1", default, DateTime.UtcNow).Status);
        Assert.All(board.Ops, o => Assert.False(o.Active));
    }

    [Fact]
    public void Commit_DuplicateClientMessageId_ReturnsDuplicateWithoutReapplying()
    {
        var board = new RoomBoardState();
        var user = Guid.NewGuid();

        var first = board.Commit(user, MessageType.DrawLine, "retry-msg-1", LinePayload(), DateTime.UtcNow);
        var dup = board.Commit(user, MessageType.DrawLine, "retry-msg-1", LinePayload(), DateTime.UtcNow);

        Assert.Equal(CommitStatus.Committed, first.Status);
        Assert.Equal(CommitStatus.Duplicate, dup.Status);
        Assert.Equal(first.Sequence, dup.Sequence);
        Assert.Single(board.Ops);
        Assert.Equal(1, board.LastSequence);
    }

    [Fact]
    public void SnapshotAndReplay_RestoresBoardUndoRedoAndDedupeState()
    {
        var board = new RoomBoardState();
        var user = Guid.NewGuid();

        board.Commit(user, MessageType.DrawLine, "snap-op-001", LinePayload(0, 0, 10, 10), DateTime.UtcNow);
        board.Commit(user, MessageType.DrawLine, "snap-op-002", LinePayload(10, 10, 20, 20), DateTime.UtcNow);
        board.Commit(user, MessageType.Undo, "snap-op-003", default, DateTime.UtcNow);

        var json = board.ToSnapshotJson();
        var restored = RoomBoardState.FromSnapshotJson(json);

        // Replay an already-snapshotted sequence (no-op) and one newer sequence after snapshot.
        restored.Replay(user, MessageType.DrawLine, "snap-op-002", LinePayload(10, 10, 20, 20), 2, DateTime.UtcNow);
        restored.Replay(user, MessageType.DrawLine, "post-op-004", LinePayload(30, 30, 40, 40), 4, DateTime.UtcNow);

        Assert.Equal(4, restored.LastSequence);
        Assert.Equal(3, restored.Ops.Count);
        Assert.True(restored.Ops[0].Active);
        Assert.False(restored.Ops[1].Active); // undone before snapshot
        Assert.True(restored.Ops[2].Active);  // replayed after snapshot

        // Dedupe history survived snapshot.
        var dup = restored.Commit(user, MessageType.DrawLine, "snap-op-001", LinePayload(), DateTime.UtcNow);
        Assert.Equal(CommitStatus.Duplicate, dup.Status);
        Assert.Equal(1, dup.Sequence);

        // Undo stack survived snapshot + replay.
        var undo = restored.Commit(user, MessageType.Undo, "post-und-05", default, DateTime.UtcNow);
        Assert.Equal(CommitStatus.Committed, undo.Status);
        Assert.False(restored.Ops[2].Active);
    }
}
