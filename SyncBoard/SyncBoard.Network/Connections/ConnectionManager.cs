using System.Collections.Concurrent;

namespace SyncBoard.Network.Connections;

/// <summary>Registry of all authenticated sessions, by connection id. Thread-safe.</summary>
public sealed class ConnectionManager
{
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();

    public int Count => _sessions.Count;

    public void Add(ClientSession session) => _sessions[session.ConnectionId] = session;
    public bool Remove(ClientSession session) => _sessions.TryRemove(session.ConnectionId, out _);
    public bool TryGet(string connectionId, out ClientSession session) => _sessions.TryGetValue(connectionId, out session!);

    public IEnumerable<ClientSession> GetByUser(Guid userId) => _sessions.Values.Where(s => s.UserId == userId);
    public IEnumerable<ClientSession> All => _sessions.Values;
}
