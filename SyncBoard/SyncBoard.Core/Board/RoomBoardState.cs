using System.Text.Json;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Protocol;

namespace SyncBoard.Core.Board;

/// <summary>
/// The authoritative, ordered state of ONE room's whiteboard.
///
/// THREAD SAFETY: this class is intentionally NOT thread-safe. Each room owns exactly one instance and the
/// RoomRuntime guards every call with that room's private lock. Rooms never share a lock, so different rooms
/// process operations in parallel while operations inside one room are strictly serialised - which is what
/// gives us a gap-free, monotonically increasing sequence number per room.
///
/// UNDO / REDO semantics: every user has their own undo stack and redo stack.
///   * Undo  = deactivate the sender's most recent still-undoable action (a drawn element, or a board clear).
///   * Redo  = re-apply the last undone action of the sender. Drawing something new clears the sender's redo stack.
/// Because the server resolves what an Undo/Redo affects (inside the room lock), two users pressing Undo at the
/// same time can never undo each other's work or the same element twice.
/// </summary>
public sealed class RoomBoardState
{
    public const int MaxDedupEntries = 5000;
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly List<BoardOp> _ops = new();                       // drawable elements only, ordered by sequence
    private readonly Dictionary<long, BoardOp> _bySeq = new();
    private readonly Dictionary<Guid, List<UndoEntry>> _undo = new();
    private readonly Dictionary<Guid, List<UndoEntry>> _redo = new();
    private readonly Dictionary<string, long> _dedup = new();
    private readonly Queue<string> _dedupOrder = new();

    public long LastSequence { get; private set; }
    public IReadOnlyList<BoardOp> Ops => _ops;

    // ------------------------------------------------------------------ live commits

    /// <summary>Validate + apply + sequence one operation coming from a client.</summary>
    public CommitResult Commit(Guid userId, MessageType type, string? clientMessageId, JsonElement payload, DateTime nowUtc)
    {
        if (!type.IsDrawingOperation()) return CommitResult.Rejected("Not a drawing operation.");

        if (clientMessageId != null && _dedup.TryGetValue(DedupKey(userId, clientMessageId), out var existing))
            return CommitResult.Duplicate(existing);          // already committed (e.g. client resent after reconnect)

        long next = LastSequence + 1;
        if (!TryApply(userId, type, clientMessageId, payload, next, nowUtc, out var op, out var reason))
            return CommitResult.Rejected(reason ?? "Rejected.");
        return CommitResult.Committed(op!);
    }

    /// <summary>Re-apply an operation read from the database (restore after restart).</summary>
    public void Replay(Guid userId, MessageType type, string? clientMessageId, JsonElement payload, long sequence, DateTime createdAt)
    {
        if (sequence <= LastSequence) return;                 // already contained in the snapshot
        if (!TryApply(userId, type, clientMessageId, payload, sequence, createdAt, out _, out _))
            LastSequence = sequence;                          // keep numbering gap-free even for a no-op replay
    }

    // ------------------------------------------------------------------ core

    private bool TryApply(Guid userId, MessageType type, string? clientMessageId, JsonElement payload,
        long seq, DateTime at, out BoardOp? op, out string? reason)
    {
        reason = null;
        op = null;
        if (payload.ValueKind == JsonValueKind.Undefined) payload = EmptyObject;

        switch (type)
        {
            case MessageType.Undo:
            {
                if (!TryUndo(userId, out var effect)) { reason = "Nothing to undo."; return false; }
                op = new BoardOp { Sequence = seq, UserId = userId, Type = type, ClientMessageId = clientMessageId, CreatedAt = at, Payload = ProtocolJson.ToElement(effect!) };
                break;
            }
            case MessageType.Redo:
            {
                if (!TryRedo(userId, out var effect)) { reason = "Nothing to redo."; return false; }
                op = new BoardOp { Sequence = seq, UserId = userId, Type = type, ClientMessageId = clientMessageId, CreatedAt = at, Payload = ProtocolJson.ToElement(effect!) };
                break;
            }
            case MessageType.ClearBoard:
            {
                var affected = _ops.Where(o => o.Active).Select(o => o.Sequence).ToArray();
                if (affected.Length == 0) { reason = "Board is already empty."; return false; }
                foreach (var s in affected) _bySeq[s].Active = false;
                Push(_undo, userId, new UndoEntry(seq, UndoKind.Clear, affected));
                _redo.Remove(userId);
                op = new BoardOp { Sequence = seq, UserId = userId, Type = type, ClientMessageId = clientMessageId, CreatedAt = at, Payload = ProtocolJson.ToElement(new ClearEffect(affected)) };
                break;
            }
            default:
            {
                if (!type.IsDrawableElement()) { reason = "Unsupported operation."; return false; }
                op = new BoardOp { Sequence = seq, UserId = userId, Type = type, ClientMessageId = clientMessageId, CreatedAt = at, Payload = payload, Active = true };
                _ops.Add(op);
                _bySeq[seq] = op;
                Push(_undo, userId, new UndoEntry(seq, UndoKind.Draw, new[] { seq }));
                _redo.Remove(userId);                           // a new action invalidates the redo history
                break;
            }
        }

        LastSequence = seq;
        Remember(userId, clientMessageId, seq);
        return true;
    }

    private bool TryUndo(Guid userId, out UndoEffect? effect)
    {
        effect = null;
        if (!_undo.TryGetValue(userId, out var stack) || stack.Count == 0) return false;
        var entry = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        SetActive(entry, entry.Kind == UndoKind.Clear);          // undo(draw) => hide it ; undo(clear) => bring everything back
        Push(_redo, userId, entry);
        effect = new UndoEffect(entry.Sequence, entry.Kind, entry.Affected);
        return true;
    }

    private bool TryRedo(Guid userId, out UndoEffect? effect)
    {
        effect = null;
        if (!_redo.TryGetValue(userId, out var stack) || stack.Count == 0) return false;
        var entry = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        SetActive(entry, entry.Kind == UndoKind.Draw);           // redo(draw) => show it ; redo(clear) => clear again
        Push(_undo, userId, entry);
        effect = new UndoEffect(entry.Sequence, entry.Kind, entry.Affected);
        return true;
    }

    private void SetActive(UndoEntry entry, bool active)
    {
        foreach (var s in entry.Affected)
            if (_bySeq.TryGetValue(s, out var o)) o.Active = active;
    }

    private static void Push(Dictionary<Guid, List<UndoEntry>> map, Guid userId, UndoEntry e)
    {
        if (!map.TryGetValue(userId, out var list)) map[userId] = list = new List<UndoEntry>();
        list.Add(e);
    }

    // ------------------------------------------------------------------ duplicate protection

    public static string DedupKey(Guid userId, string messageId) => $"{userId:N}:{messageId}";

    private void Remember(Guid userId, string? messageId, long seq)
    {
        if (messageId == null) return;
        var key = DedupKey(userId, messageId);
        if (_dedup.TryAdd(key, seq))
        {
            _dedupOrder.Enqueue(key);
            while (_dedupOrder.Count > MaxDedupEntries) _dedup.Remove(_dedupOrder.Dequeue());
        }
    }

    // ------------------------------------------------------------------ snapshots

    public BoardSnapshotData ToSnapshot()
    {
        var data = new BoardSnapshotData { LastSequence = LastSequence };
        foreach (var o in _ops)
            data.Ops.Add(new SnapshotOp(o.Sequence, o.UserId.ToString("N"), o.Type, o.ClientMessageId, o.Payload, o.Active, o.CreatedAt));
        foreach (var (u, list) in _undo) data.Undo[u.ToString("N")] = list.Select(e => new SnapshotUndoEntry(e.Sequence, e.Kind, e.Affected)).ToList();
        foreach (var (u, list) in _redo) data.Redo[u.ToString("N")] = list.Select(e => new SnapshotUndoEntry(e.Sequence, e.Kind, e.Affected)).ToList();
        foreach (var key in _dedupOrder) data.Dedup.Add(new SnapshotDedup(key, _dedup[key]));
        return data;
    }

    public string ToSnapshotJson() => ProtocolJson.Serialize(ToSnapshot());

    public static RoomBoardState FromSnapshot(BoardSnapshotData data)
    {
        var s = new RoomBoardState { LastSequence = data.LastSequence };
        foreach (var o in data.Ops)
        {
            var op = new BoardOp
            {
                Sequence = o.Seq, UserId = Guid.ParseExact(o.UserId, "N"), Type = o.Type, ClientMessageId = o.MessageId,
                Payload = o.Payload, Active = o.Active, CreatedAt = o.CreatedAt
            };
            s._ops.Add(op);
            s._bySeq[op.Sequence] = op;
        }
        foreach (var (u, list) in data.Undo) s._undo[Guid.ParseExact(u, "N")] = list.Select(e => new UndoEntry(e.Seq, e.Kind, e.Affected)).ToList();
        foreach (var (u, list) in data.Redo) s._redo[Guid.ParseExact(u, "N")] = list.Select(e => new UndoEntry(e.Seq, e.Kind, e.Affected)).ToList();
        foreach (var d in data.Dedup)
        {
            s._dedup[d.Key] = d.Seq;
            s._dedupOrder.Enqueue(d.Key);
        }
        return s;
    }

    public static RoomBoardState FromSnapshotJson(string json)
        => FromSnapshot(ProtocolJson.Deserialize<BoardSnapshotData>(json) ?? new BoardSnapshotData());
}
