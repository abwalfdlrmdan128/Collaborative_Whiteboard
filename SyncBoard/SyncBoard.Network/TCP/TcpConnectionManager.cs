using System.Collections.Concurrent;

namespace SyncBoard.Network.TCP;

/// <summary>Tracks every open TCP socket handler (authenticated or not) so the server can enforce limits and shut down gracefully.</summary>
public sealed class TcpConnectionManager
{
    private readonly ConcurrentDictionary<long, (TcpClientHandler Handler, Task Task)> _handlers = new();
    private long _nextId;

    public int Count => _handlers.Count;

    public long NextId() => Interlocked.Increment(ref _nextId);

    public void Track(TcpClientHandler handler, Task running) => _handlers[handler.Id] = (handler, running);

    public void Untrack(TcpClientHandler handler) => _handlers.TryRemove(handler.Id, out _);

    /// <summary>Ask every connection to close, then wait (bounded) for all handler tasks to finish.</summary>
    public async Task ShutdownAsync(TimeSpan timeout)
    {
        var snapshot = _handlers.Values.ToArray();
        foreach (var (handler, _) in snapshot) handler.Close("server shutting down");
        try { await Task.WhenAll(snapshot.Select(h => h.Task)).WaitAsync(timeout); }
        catch (TimeoutException) { /* give up waiting; sockets are closed when the process exits */ }
        catch (Exception) { /* individual handler failures are logged by the handlers themselves */ }
    }
}
