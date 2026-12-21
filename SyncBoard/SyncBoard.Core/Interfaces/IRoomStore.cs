using SyncBoard.Core.Entities;
using SyncBoard.Core.Enums;

namespace SyncBoard.Core.Interfaces;

public sealed record StoredMember(Guid UserId, string DisplayName, RoomRole Role);

/// <summary>Persistence of users, rooms and memberships (implemented by EF Core, or in-memory for development/tests).</summary>
public interface IRoomStore
{
    Task<User> CreateUserAsync(string displayName, CancellationToken ct = default);
    Task<User?> FindUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Creates the room AND the owner's membership. Returns null when the room code already exists.</summary>
    Task<Room?> CreateRoomAsync(string roomCode, string name, Guid ownerId, bool isPrivate, string? passcodeHash, CancellationToken ct = default);
    Task<Room?> FindRoomByCodeAsync(string roomCode, CancellationToken ct = default);

    Task AddMemberAsync(Guid roomId, Guid userId, RoomRole role, CancellationToken ct = default);
    Task<bool> RemoveMemberAsync(Guid roomId, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<StoredMember>> GetMembersAsync(Guid roomId, CancellationToken ct = default);
}
