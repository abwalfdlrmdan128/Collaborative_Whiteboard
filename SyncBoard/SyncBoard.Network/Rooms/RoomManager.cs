using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncBoard.Core.Board;
using SyncBoard.Core.Entities;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Interfaces;
using SyncBoard.Core.Options;
using SyncBoard.Network.Connections;
using SyncBoard.Network.Persistence;

namespace SyncBoard.Network.Rooms;

/// <summary>
/// Registry of live rooms (room code -> <see cref="RoomRuntime"/>). A room that exists in the database but is not in
/// memory (e.g. after a server restart) is loaded lazily: latest snapshot + all operations after it are replayed.
/// </summary>
public sealed class RoomManager
{
    private readonly ConcurrentDictionary<string, RoomRuntime> _rooms = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _loadLocks = new(StringComparer.Ordinal);
    private readonly IRoomStore _rooms_store;
    private readonly IBoardStore _boards;
    private readonly PersistenceQueue _persistence;
    private readonly NetworkOptions _options;
    private readonly ServerEndpointInfo _endpoints;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<RoomManager> _log;

    public RoomManager(IRoomStore roomStore, IBoardStore boards, PersistenceQueue persistence,
        IOptions<NetworkOptions> options, ServerEndpointInfo endpoints, ILoggerFactory loggers)
    {
        _rooms_store = roomStore;
        _boards = boards;
        _persistence = persistence;
        _options = options.Value;
        _endpoints = endpoints;
        _loggers = loggers;
        _log = loggers.CreateLogger<RoomManager>();
    }

    public int RoomCount => _rooms.Count;
    public IEnumerable<RoomRuntime> Rooms => _rooms.Values;

    public bool TryGet(string roomCode, out RoomRuntime room) => _rooms.TryGetValue(roomCode, out room!);

    /// <summary>Register a brand-new room in the runtime (called right after it was created in the database).</summary>
    public RoomRuntime Register(Room room, IEnumerable<MemberInfo> members)
        => _rooms.GetOrAdd(room.RoomCode, _ => NewRuntime(room, new RoomBoardState(), members));

    public async Task<RoomRuntime?> GetOrLoadAsync(string roomCode, CancellationToken ct = default)
    {
        if (_rooms.TryGetValue(roomCode, out var existing)) return existing;

        var gate = _loadLocks.GetOrAdd(roomCode, _ => new SemaphoreSlim(1, 1));   // per-room load lock, not global
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_rooms.TryGetValue(roomCode, out existing)) return existing;

            var room = await _rooms_store.FindRoomByCodeAsync(roomCode, ct).ConfigureAwait(false);
            if (room == null || !room.IsActive) return null;

            var members = (await _rooms_store.GetMembersAsync(room.Id, ct).ConfigureAwait(false))
                .Select(m => new MemberInfo(m.UserId, m.DisplayName, m.Role)).ToList();
            var board = await LoadBoardAsync(room, ct).ConfigureAwait(false);

            var runtime = NewRuntime(room, board, members);
            _rooms[roomCode] = runtime;
            _log.LogInformation("Room {Room} loaded from storage at sequence {Seq}", roomCode, board.LastSequence);
            return runtime;
        }
        finally { gate.Release(); }
    }

    private RoomRuntime NewRuntime(Room room, RoomBoardState board, IEnumerable<MemberInfo> members)
        => new(room, board, members, _persistence, _options, _endpoints, _loggers.CreateLogger($"Room.{room.RoomCode}"));

    /// <summary>Restore = latest snapshot (if any) + replay every operation recorded after it.</summary>
    private async Task<RoomBoardState> LoadBoardAsync(Room room, CancellationToken ct)
    {
        RoomBoardState state = new();
        long after = 0;

        var snapshot = await _boards.GetLatestSnapshotAsync(room.Id, ct).ConfigureAwait(false);
        if (snapshot != null)
        {
            try
            {
                state = RoomBoardState.FromSnapshotJson(snapshot.SnapshotData);
                after = snapshot.LastSequenceNumber;
            }
            catch (JsonException ex)
            {
                _log.LogError(ex, "Snapshot of room {Room} is corrupt; replaying the full log instead.", room.RoomCode);
                state = new RoomBoardState();
                after = 0;
            }
        }

        var ops = await _boards.GetOperationsAfterAsync(room.Id, after, ct).ConfigureAwait(false);
        foreach (var o in ops)
        {
            if (!Enum.TryParse<MessageType>(o.OperationType, out var type)) continue;
            using var doc = JsonDocument.Parse(o.Payload);
            state.Replay(o.UserId, type, o.ClientMessageId, doc.RootElement.Clone(), o.SequenceNumber, o.CreatedAt);
        }
        return state;
    }
}
