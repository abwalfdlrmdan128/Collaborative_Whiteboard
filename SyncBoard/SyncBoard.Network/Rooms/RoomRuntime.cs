using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SyncBoard.Core.Board;
using SyncBoard.Core.DTOs;
using SyncBoard.Core.Entities;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Options;
using SyncBoard.Core.Protocol;
using SyncBoard.Network.Connections;
using SyncBoard.Network.Persistence;

namespace SyncBoard.Network.Rooms;

public sealed record MemberInfo(Guid UserId, string DisplayName, RoomRole Role);

/// <summary>
/// The live, in-memory state of ONE room: its members, its connected sessions and its whiteboard.
///
/// CONCURRENCY STRATEGY
///  * Every room has its own private lock (<see cref="_gate"/>). There is no global lock, so rooms never block each other.
///  * Everything that must be atomic for the room happens inside that lock, and none of it awaits or does I/O:
///        assign sequence number -> apply to board state (undo/redo/dedupe) -> enqueue DB write -> enqueue the
///        framed bytes into each member's outgoing channel -> maybe enqueue a snapshot.
///    Enqueueing into a Channel is non-blocking, so the lock is held for microseconds.
///  * Because the broadcast enqueue happens INSIDE the lock, every client's outgoing queue receives operations in
///    exactly the order of their sequence numbers; a per-connection writer task then sends them in that order over TCP.
///  * A joining client is attached to the room and receives the board state INSIDE the same lock, so it can neither
///    miss an operation nor see one twice (everything after the snapshot arrives as a normal broadcast).
/// </summary>
public sealed class RoomRuntime
{
    private readonly Lock _gate = new();
    private readonly RoomBoardState _board;
    private readonly PersistenceQueue _persistence;
    private readonly NetworkOptions _options;
    private readonly ServerEndpointInfo _endpoints;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();
    private long _opsSinceSnapshot;

    public RoomRuntime(Room room, RoomBoardState board, IEnumerable<MemberInfo> members,
        PersistenceQueue persistence, NetworkOptions options, ServerEndpointInfo endpoints, ILogger log)
    {
        RoomId = room.Id;
        Code = room.RoomCode;
        Name = room.Name;
        OwnerId = room.OwnerId;
        IsPrivate = room.IsPrivate;
        _board = board;
        _persistence = persistence;
        _options = options;
        _endpoints = endpoints;
        _log = log;
        foreach (var m in members) Members[m.UserId] = m;
    }

    public Guid RoomId { get; }
    public string Code { get; }
    public string Name { get; }
    public Guid OwnerId { get; }
    public bool IsPrivate { get; }

    public ConcurrentDictionary<Guid, MemberInfo> Members { get; } = new();
    public IEnumerable<ClientSession> Sessions => _sessions.Values;
    public int SessionCount => _sessions.Count;
    public int OnlineUserCount => _sessions.Values.Select(s => s.UserId).Distinct().Count();
    public bool HasSessionFor(Guid userId) => _sessions.Values.Any(s => s.UserId == userId);
    public long LastSequence { get { lock (_gate) return _board.LastSequence; } }

    // ------------------------------------------------------------------ membership / presence

    public IReadOnlyList<MemberDto> GetMemberDtos()
    {
        var online = _sessions.Values.Select(s => s.UserId).ToHashSet();
        return Members.Values.OrderBy(m => m.DisplayName)
            .Select(m => new MemberDto(m.UserId.ToString("N"), m.DisplayName, m.Role, online.Contains(m.UserId))).ToList();
    }

    /// <summary>Atomically: add the session, send AuthOk + the current board (chunked). Then announce the user.</summary>
    public void AttachSession(ClientSession session)
    {
        bool firstForUser;
        lock (_gate)
        {
            firstForUser = !HasSessionFor(session.UserId);
            _sessions[session.ConnectionId] = session;

            var authOk = new AuthOkPayload(session.ConnectionId, session.UserId.ToString("N"), session.DisplayName, session.Role,
                Code, Name, session.UdpToken, _endpoints.UdpPort, _board.LastSequence, GetMemberDtos());
            session.Send(Envelope.Create(MessageType.AuthOk, Code, null, authOk));
            foreach (var frame in BuildStateFrames()) session.Sender.TrySend(frame);
        }

        if (firstForUser && Members.TryGetValue(session.UserId, out var m))
        {
            var dto = new MemberDto(m.UserId.ToString("N"), m.DisplayName, m.Role, true);
            Broadcast(Envelope.Create(MessageType.UserJoined, Code, null, new UserJoinedPayload(dto)), except: session);
        }
    }

    public void DetachSession(ClientSession session)
    {
        if (!_sessions.TryRemove(session.ConnectionId, out _)) return;
        if (!HasSessionFor(session.UserId))
            Broadcast(Envelope.Create(MessageType.UserLeft, Code, null, new UserLeftPayload(session.UserId.ToString("N"), false)));
    }

    public void AddMember(MemberInfo member)
    {
        Members[member.UserId] = member;
    }

    /// <summary>Explicit "leave room": forget the member and drop all of their connections.</summary>
    public void RemoveMember(Guid userId)
    {
        Members.TryRemove(userId, out _);
        foreach (var s in _sessions.Values.Where(s => s.UserId == userId).ToList())
            s.Sender.Close("left the room");
        Broadcast(Envelope.Create(MessageType.UserLeft, Code, null, new UserLeftPayload(userId.ToString("N"), true)));
    }

    // ------------------------------------------------------------------ committed operations

    public void SubmitOperation(ClientSession sender, Envelope request)
    {
        lock (_gate)
        {
            var payload = request.Payload ?? default;
            var result = _board.Commit(sender.UserId, request.MessageType, request.MessageId, payload, DateTime.UtcNow);

            switch (result.Status)
            {
                case CommitStatus.Rejected:
                    sender.Send(Envelope.Create(MessageType.OperationRejected, Code, null,
                        new OperationRejectedPayload(request.MessageId, result.Reason ?? "Rejected.")));
                    return;

                case CommitStatus.Duplicate:
                    // Same operation sent twice (e.g. resent after a reconnect): confirm it, do not apply it again.
                    sender.Send(Envelope.Create(MessageType.OperationAck, Code, sender.UserId.ToString("N"),
                        new OperationAckPayload(request.MessageType, null), request.MessageId, result.Sequence));
                    return;
            }

            var op = result.Op!;
            var committed = new Envelope
            {
                MessageId = request.MessageId,
                MessageType = op.Type,
                RoomId = Code,
                SenderId = sender.UserId.ToString("N"),
                Timestamp = op.CreatedAt,
                Sequence = op.Sequence,
                Payload = op.Payload
            };

            _persistence.EnqueueOperation(new DrawingOperation
            {
                RoomId = RoomId,
                UserId = sender.UserId,
                SequenceNumber = op.Sequence,
                OperationType = op.Type.ToString(),
                Payload = op.Payload.GetRawText(),
                ClientMessageId = op.ClientMessageId,
                CreatedAt = op.CreatedAt
            });

            // broadcast to everyone else, in sequence order (we are still inside the lock)
            var frame = committed.ToFrame();
            foreach (var s in _sessions.Values)
                if (!ReferenceEquals(s, sender)) s.Sender.TrySend(frame);

            // acknowledge the sender: plain drawing ops need no payload back; Undo/Redo/Clear carry the resolved effect
            JsonElement? effect = op.Type.IsDrawableElement() ? null : op.Payload;
            sender.Send(Envelope.Create(MessageType.OperationAck, Code, committed.SenderId,
                new OperationAckPayload(op.Type, effect), request.MessageId, op.Sequence));

            if (++_opsSinceSnapshot >= _options.SnapshotEveryNOperations)
            {
                _opsSinceSnapshot = 0;
                _persistence.EnqueueSnapshot(new BoardSnapshot
                {
                    RoomId = RoomId,
                    SnapshotData = _board.ToSnapshotJson(),
                    LastSequenceNumber = _board.LastSequence,
                    CreatedAt = DateTime.UtcNow
                });
                _log.LogDebug("Snapshot queued for room {Room} at sequence {Seq}", Code, _board.LastSequence);
            }
        }
    }

    /// <summary>Send the full current board to one session (used by RequestState).</summary>
    public void SendStateTo(ClientSession session)
    {
        lock (_gate)
            foreach (var frame in BuildStateFrames()) session.Sender.TrySend(frame);
    }

    public void Broadcast(Envelope envelope, ClientSession? except = null)
    {
        var frame = envelope.ToFrame();
        foreach (var s in _sessions.Values)
            if (!ReferenceEquals(s, except)) s.Sender.TrySend(frame);
    }

    /// <summary>Read-only copy of the board for the HTTP API.</summary>
    public BoardStatePayload GetBoardCopy()
    {
        lock (_gate)
        {
            var ops = _board.Ops.Select(o => new BoardOpDto(o.Sequence, o.UserId.ToString("N"), o.Type, o.ClientMessageId, o.Payload, o.Active)).ToList();
            return new BoardStatePayload(0, true, _board.LastSequence, ops);
        }
    }

    // ------------------------------------------------------------------ helpers

    private List<byte[]> BuildStateFrames()
    {
        var frames = new List<byte[]>();
        var chunk = new List<BoardOpDto>();
        int estimate = 0, index = 0;
        foreach (var op in _board.Ops)
        {
            chunk.Add(new BoardOpDto(op.Sequence, op.UserId.ToString("N"), op.Type, op.ClientMessageId, op.Payload, op.Active));
            estimate += op.Payload.GetRawText().Length + 160;
            if (estimate >= 120_000 || chunk.Count >= 500)
            {
                frames.Add(MakeChunk(index++, false, chunk));
                chunk = new List<BoardOpDto>();
                estimate = 0;
            }
        }
        frames.Add(MakeChunk(index, true, chunk));
        return frames;
    }

    private byte[] MakeChunk(int index, bool last, List<BoardOpDto> ops)
        => Envelope.Create(MessageType.BoardState, Code, null, new BoardStatePayload(index, last, _board.LastSequence, ops)).ToFrame();
}
