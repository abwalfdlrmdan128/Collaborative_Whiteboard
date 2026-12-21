using System.Text.Json;
using SyncBoard.Core.Enums;

namespace SyncBoard.Core.Board;

public enum UndoKind { Draw, Clear }

/// <summary>An entry on a user's undo/redo stack.</summary>
public sealed record UndoEntry(long Sequence, UndoKind Kind, long[] Affected);

/// <summary>What an Undo/Redo did; sent to clients as the payload of the committed Undo/Redo operation.</summary>
public sealed record UndoEffect(long TargetSequence, UndoKind Kind, long[] Affected);

public sealed record ClearEffect(long[] Affected);

public sealed class BoardOp
{
    public long Sequence { get; init; }
    public Guid UserId { get; init; }
    public MessageType Type { get; init; }
    public string? ClientMessageId { get; init; }
    public JsonElement Payload { get; init; }
    public DateTime CreatedAt { get; init; }
    /// <summary>False when the element was undone / cleared. Only meaningful for drawable elements.</summary>
    public bool Active { get; set; } = true;
}

public enum CommitStatus { Committed, Duplicate, Rejected }

public sealed class CommitResult
{
    public CommitStatus Status { get; private init; }
    /// <summary>The committed operation (payload of Undo/Redo/Clear = the server-resolved effect).</summary>
    public BoardOp? Op { get; private init; }
    public long Sequence { get; private init; }
    public string? Reason { get; private init; }

    public static CommitResult Committed(BoardOp op) => new() { Status = CommitStatus.Committed, Op = op, Sequence = op.Sequence };
    public static CommitResult Duplicate(long seq) => new() { Status = CommitStatus.Duplicate, Sequence = seq };
    public static CommitResult Rejected(string reason) => new() { Status = CommitStatus.Rejected, Reason = reason };
}

// ---- snapshot serialisation shapes ----
public sealed record SnapshotOp(long Seq, string UserId, MessageType Type, string? MessageId, JsonElement Payload, bool Active, DateTime CreatedAt);
public sealed record SnapshotUndoEntry(long Seq, UndoKind Kind, long[] Affected);
public sealed record SnapshotDedup(string Key, long Seq);

public sealed class BoardSnapshotData
{
    public long LastSequence { get; set; }
    public List<SnapshotOp> Ops { get; set; } = new();
    public Dictionary<string, List<SnapshotUndoEntry>> Undo { get; set; } = new();
    public Dictionary<string, List<SnapshotUndoEntry>> Redo { get; set; } = new();
    public List<SnapshotDedup> Dedup { get; set; } = new();
}
