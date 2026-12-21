using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SyncBoard.Core.Entities;
using SyncBoard.Core.Interfaces;

namespace SyncBoard.Network.Persistence;

/// <summary>Drains the <see cref="PersistenceQueue"/> into the <see cref="IBoardStore"/> (batched, with retry).</summary>
public sealed class PersistenceWorker : BackgroundService
{
    private readonly PersistenceQueue _queue;
    private readonly IBoardStore _store;
    private readonly ILogger<PersistenceWorker> _log;

    public PersistenceWorker(PersistenceQueue queue, IBoardStore store, ILogger<PersistenceWorker> log)
    {
        _queue = queue;
        _store = store;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
                await DrainAsync(stoppingToken);
        }
        catch (OperationCanceledException) { /* shutting down */ }

        // Graceful shutdown: flush whatever is still queued so no committed operation is lost.
        using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await DrainAsync(flushCts.Token); }
        catch (OperationCanceledException) { _log.LogWarning("Persistence flush on shutdown timed out."); }
    }

    private async Task DrainAsync(CancellationToken ct)
    {
        var ops = new List<DrawingOperation>(200);
        while (_queue.Reader.TryRead(out var item))
        {
            if (item.Operation != null)
            {
                ops.Add(item.Operation);
                if (ops.Count >= 200) await WriteWithRetryAsync(() => _store.AppendOperationsAsync(Take(ops), ct), ct);
            }
            else if (item.Snapshot != null)
            {
                // keep FIFO order: operations first, then the snapshot that covers them
                if (ops.Count > 0) await WriteWithRetryAsync(() => _store.AppendOperationsAsync(Take(ops), ct), ct);
                var snap = item.Snapshot;
                await WriteWithRetryAsync(() => _store.SaveSnapshotAsync(snap, ct), ct);
            }
        }
        if (ops.Count > 0) await WriteWithRetryAsync(() => _store.AppendOperationsAsync(Take(ops), ct), ct);
    }

    private static List<DrawingOperation> Take(List<DrawingOperation> ops)
    {
        var copy = new List<DrawingOperation>(ops);
        ops.Clear();
        return copy;
    }

    private async Task WriteWithRetryAsync(Func<Task> write, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            try { await write(); return; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                attempt++;
                _log.LogError(ex, "Persisting board data failed (attempt {Attempt}); retrying.", attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(10_000, 250 * Math.Pow(2, attempt))), ct);
            }
        }
    }
}
