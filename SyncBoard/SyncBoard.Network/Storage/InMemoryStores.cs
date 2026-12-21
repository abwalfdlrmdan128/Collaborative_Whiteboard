using System.Collections.Concurrent;
using SyncBoard.Core.Entities;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Interfaces;

namespace SyncBoard.Network.Storage;

/// <summary>In-memory implementation: lets the whole system run (and be tested) without SQL Server. Data is lost on restart.</summary>
public sealed class InMemoryRoomStore : IRoomStore
{
    private readonly ConcurrentDictionary<Guid, User> _users = new();
    private readonly ConcurrentDictionary<string, Room> _rooms = new();
    private readonly ConcurrentDictionary<(Guid RoomId, Guid UserId), RoomMember> _members = new();
    private long _memberId;

    public Task<User> CreateUserAsync(string displayName, CancellationToken ct = default)
    {
        var u = new User { Id = Guid.NewGuid(), DisplayName = displayName, CreatedAt = DateTime.UtcNow };
        _users[u.Id] = u;
        return Task.FromResult(u);
    }

    public Task<User?> FindUserAsync(Guid userId, CancellationToken ct = default)
        => Task.FromResult(_users.TryGetValue(userId, out var u) ? u : null);

    public Task<Room?> CreateRoomAsync(string roomCode, string name, Guid ownerId, bool isPrivate, string? passcodeHash, CancellationToken ct = default)
    {
        var room = new Room
        {
            Id = Guid.NewGuid(), RoomCode = roomCode, Name = name, OwnerId = ownerId, CreatedAt = DateTime.UtcNow,
            IsActive = true, IsPrivate = isPrivate, PasscodeHash = passcodeHash
        };
        if (!_rooms.TryAdd(roomCode, room)) return Task.FromResult<Room?>(null);
        _members[(room.Id, ownerId)] = new RoomMember { Id = Interlocked.Increment(ref _memberId), RoomId = room.Id, UserId = ownerId, JoinedAt = DateTime.UtcNow, Role = RoomRole.Owner };
        return Task.FromResult<Room?>(room);
    }

    public Task<Room?> FindRoomByCodeAsync(string roomCode, CancellationToken ct = default)
        => Task.FromResult(_rooms.TryGetValue(roomCode, out var r) ? r : null);

    public Task AddMemberAsync(Guid roomId, Guid userId, RoomRole role, CancellationToken ct = default)
    {
        _members.TryAdd((roomId, userId), new RoomMember { Id = Interlocked.Increment(ref _memberId), RoomId = roomId, UserId = userId, JoinedAt = DateTime.UtcNow, Role = role });
        return Task.CompletedTask;
    }

    public Task<bool> RemoveMemberAsync(Guid roomId, Guid userId, CancellationToken ct = default)
        => Task.FromResult(_members.TryRemove((roomId, userId), out _));

    public Task<IReadOnlyList<StoredMember>> GetMembersAsync(Guid roomId, CancellationToken ct = default)
    {
        IReadOnlyList<StoredMember> list = _members.Values.Where(m => m.RoomId == roomId)
            .Select(m => new StoredMember(m.UserId, _users.TryGetValue(m.UserId, out var u) ? u.DisplayName : "?", m.Role))
            .ToList();
        return Task.FromResult(list);
    }
}

public sealed class InMemoryBoardStore : IBoardStore
{
    private readonly ConcurrentDictionary<Guid, List<DrawingOperation>> _ops = new();
    private readonly ConcurrentDictionary<Guid, List<BoardSnapshot>> _snaps = new();

    public Task AppendOperationsAsync(IReadOnlyList<DrawingOperation> operations, CancellationToken ct = default)
    {
        foreach (var op in operations)
        {
            var list = _ops.GetOrAdd(op.RoomId, _ => new List<DrawingOperation>());
            lock (list) list.Add(op);
        }
        return Task.CompletedTask;
    }

    public Task SaveSnapshotAsync(BoardSnapshot snapshot, CancellationToken ct = default)
    {
        var list = _snaps.GetOrAdd(snapshot.RoomId, _ => new List<BoardSnapshot>());
        lock (list) list.Add(snapshot);
        return Task.CompletedTask;
    }

    public Task<BoardSnapshot?> GetLatestSnapshotAsync(Guid roomId, CancellationToken ct = default)
    {
        if (!_snaps.TryGetValue(roomId, out var list)) return Task.FromResult<BoardSnapshot?>(null);
        lock (list) return Task.FromResult<BoardSnapshot?>(list.OrderByDescending(s => s.LastSequenceNumber).FirstOrDefault());
    }

    public Task<IReadOnlyList<DrawingOperation>> GetOperationsAfterAsync(Guid roomId, long afterSequence, CancellationToken ct = default)
    {
        if (!_ops.TryGetValue(roomId, out var list)) return Task.FromResult<IReadOnlyList<DrawingOperation>>(Array.Empty<DrawingOperation>());
        lock (list)
            return Task.FromResult<IReadOnlyList<DrawingOperation>>(
                list.Where(o => o.SequenceNumber > afterSequence).OrderBy(o => o.SequenceNumber).ToList());
    }
}
