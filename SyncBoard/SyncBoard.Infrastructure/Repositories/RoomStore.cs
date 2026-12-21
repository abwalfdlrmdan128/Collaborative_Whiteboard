using Microsoft.EntityFrameworkCore;
using SyncBoard.Core.Entities;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Interfaces;
using SyncBoard.Infrastructure.Data;

namespace SyncBoard.Infrastructure.Repositories;

/// <summary>
/// EF Core implementation of <see cref="IRoomStore"/>. It is registered as a singleton (the socket server is a
/// singleton too), so it uses a DbContext FACTORY: every call gets its own short-lived DbContext.
/// </summary>
public sealed class RoomStore : IRoomStore
{
    private readonly IDbContextFactory<SyncBoardDbContext> _factory;

    public RoomStore(IDbContextFactory<SyncBoardDbContext> factory) => _factory = factory;

    public async Task<User> CreateUserAsync(string displayName, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var user = new User { Id = Guid.NewGuid(), DisplayName = displayName, CreatedAt = DateTime.UtcNow };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task<User?> FindUserAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
    }

    public async Task<Room?> CreateRoomAsync(string roomCode, string name, Guid ownerId, bool isPrivate, string? passcodeHash, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        if (await db.Rooms.AnyAsync(r => r.RoomCode == roomCode, ct)) return null;

        var room = new Room
        {
            Id = Guid.NewGuid(), RoomCode = roomCode, Name = name, OwnerId = ownerId, CreatedAt = DateTime.UtcNow,
            IsActive = true, IsPrivate = isPrivate, PasscodeHash = passcodeHash
        };
        db.Rooms.Add(room);
        db.RoomMembers.Add(new RoomMember { RoomId = room.Id, UserId = ownerId, JoinedAt = DateTime.UtcNow, Role = RoomRole.Owner });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return null;    // lost a race for the same code (unique index): the caller generates another one
        }
        return room;
    }

    public async Task<Room?> FindRoomByCodeAsync(string roomCode, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Rooms.AsNoTracking().FirstOrDefaultAsync(r => r.RoomCode == roomCode, ct);
    }

    public async Task AddMemberAsync(Guid roomId, Guid userId, RoomRole role, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        if (await db.RoomMembers.AnyAsync(m => m.RoomId == roomId && m.UserId == userId, ct)) return;
        db.RoomMembers.Add(new RoomMember { RoomId = roomId, UserId = userId, JoinedAt = DateTime.UtcNow, Role = role });
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> RemoveMemberAsync(Guid roomId, Guid userId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        int deleted = await db.RoomMembers.Where(m => m.RoomId == roomId && m.UserId == userId).ExecuteDeleteAsync(ct);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<StoredMember>> GetMembersAsync(Guid roomId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var rows = await db.RoomMembers.AsNoTracking()
            .Where(m => m.RoomId == roomId)
            .Select(m => new { m.UserId, m.User!.DisplayName, m.Role })
            .ToListAsync(ct);
        return rows.Select(r => new StoredMember(r.UserId, r.DisplayName, r.Role)).ToList();
    }
}
