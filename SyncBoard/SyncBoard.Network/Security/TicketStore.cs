using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Options;
using SyncBoard.Core.Security;

namespace SyncBoard.Network.Security;

public sealed record SessionTicket(Guid UserId, string DisplayName, string RoomCode, RoomRole Role, DateTime ExpiresAtUtc);

/// <summary>
/// Tickets are the bridge between the HTTP world (MVC validated the room / passcode) and the raw TCP world.
/// MVC issues a random 256-bit ticket; the agent presents it in its TCP Auth message; the server maps it back to a
/// user + room. The ticket stays valid until it expires or the user leaves, so the agent can reconnect with it.
/// </summary>
public sealed class TicketStore
{
    private readonly ConcurrentDictionary<string, SessionTicket> _tickets = new();
    private readonly TimeSpan _lifetime;
    private int _issued;

    public TicketStore(IOptions<NetworkOptions> options) => _lifetime = TimeSpan.FromHours(options.Value.TicketLifetimeHours);

    public string Issue(Guid userId, string displayName, string roomCode, RoomRole role)
    {
        if (Interlocked.Increment(ref _issued) % 100 == 0) PurgeExpired();
        var token = SecretHasher.NewToken(32);
        _tickets[token] = new SessionTicket(userId, displayName, roomCode, role, DateTime.UtcNow + _lifetime);
        return token;
    }

    public bool TryGet(string ticket, out SessionTicket result)
    {
        if (_tickets.TryGetValue(ticket, out result!))
        {
            if (result.ExpiresAtUtc > DateTime.UtcNow) return true;
            _tickets.TryRemove(ticket, out _);
        }
        return false;
    }

    public void RevokeUser(Guid userId, string roomCode)
    {
        foreach (var (key, t) in _tickets)
            if (t.UserId == userId && t.RoomCode == roomCode) _tickets.TryRemove(key, out _);
    }

    public void PurgeExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var (key, t) in _tickets)
            if (t.ExpiresAtUtc <= now) _tickets.TryRemove(key, out _);
    }

    public int Count => _tickets.Count;
}
