using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SyncBoard.Core.DTOs;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Protocol;

namespace SyncBoard.Agent.TCP;

/// <summary>
/// The agent's TCP connection to the central server (<see cref="TcpClient"/> / <see cref="NetworkStream"/>).
/// ConnectAsync + Auth, SendAsync, a receive loop, DisconnectAsync, a heartbeat, and automatic reconnection with
/// exponential backoff (+ jitter). After every reconnect it authenticates again with the same ticket, and the server
/// replays the board state, so the browser recovers without user action.
/// </summary>
public sealed class TcpClientService : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _ticket;
    private readonly int _maxFrame;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private NetworkStream? _stream;
    private Task? _loop;

    public TcpClientService(string host, int port, string ticket, int maxFrameBytes, ILogger log)
    {
        _host = host;
        _port = port;
        _ticket = ticket;
        _maxFrame = maxFrameBytes;
        _log = log;
    }

    /// <summary>connecting | connected | reconnecting | authFailed | disconnected</summary>
    public event Action<string, string?>? StateChanged;
    /// <summary>Every server message except Pong, together with its raw JSON text.</summary>
    public event Func<Envelope, string, Task>? MessageReceived;
    public event Action<AuthOkPayload>? Authenticated;

    public bool IsConnected => _stream != null;

    public void Start() => _loop = Task.Run(() => RunAsync(_cts.Token));

    // ------------------------------------------------------------------ connection loop with exponential backoff

    private async Task RunAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            StateChanged?.Invoke(attempt == 0 ? "connecting" : "reconnecting", null);
            try
            {
                using var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(_host, _port, ct);
                var stream = client.GetStream();
                _stream = stream;

                await WriteAsync(Envelope.Create(MessageType.Auth, null, null, new AuthRequest(_ticket)), ct);

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var heartbeat = Task.Run(() => HeartbeatLoopAsync(connCts.Token), CancellationToken.None);
                try
                {
                    var permanent = await ReceiveLoopAsync(stream, () => attempt = 0, ct);
                    if (permanent) return;                       // invalid ticket: reconnecting would never help
                }
                finally
                {
                    connCts.Cancel();
                    _stream = null;
                    try { await heartbeat; } catch { /* ignore */ }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or InvalidDataException or ObjectDisposedException)
            {
                _log.LogWarning("TCP connection problem: {Message}", ex.Message);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Unexpected TCP client error.");
            }

            _stream = null;
            if (ct.IsCancellationRequested) break;

            attempt++;
            var delay = Backoff(attempt);
            StateChanged?.Invoke("reconnecting", $"retry in {delay.TotalSeconds:0.#}s");
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
        }
        StateChanged?.Invoke("disconnected", null);
    }

    /// <summary>1s, 2s, 4s ... capped at 30s, with +-20% jitter so many agents do not reconnect in lockstep.</summary>
    public static TimeSpan Backoff(int attempt)
    {
        double seconds = Math.Min(30, Math.Pow(2, Math.Max(0, attempt - 1)));
        double jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
        return TimeSpan.FromSeconds(seconds * jitter);
    }

    /// <returns>true if the failure is permanent (AuthFail).</returns>
    private async Task<bool> ReceiveLoopAsync(NetworkStream stream, Action onAuthenticated, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(45));        // server answers our 15s Pings; silence = dead link
            byte[]? body;
            try { body = await FrameCodec.ReadFrameAsync(stream, _maxFrame, readCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new IOException("Server stopped responding."); }
            if (body == null) throw new IOException("Server closed the connection.");

            Envelope? env;
            try { env = ProtocolJson.Deserialize<Envelope>(body); }
            catch (JsonException) { continue; }
            if (env == null) continue;

            switch (env.MessageType)
            {
                case MessageType.Pong:
                    await RaiseAsync(env, body);
                    continue;

                case MessageType.AuthFail:
                    StateChanged?.Invoke("authFailed", env.Payload is { } p ? ProtocolJson.FromElement<AuthFailPayload>(p)?.Reason : null);
                    await RaiseAsync(env, body);
                    return true;

                case MessageType.AuthOk:
                    if (env.Payload is { } okPayload && ProtocolJson.FromElement<AuthOkPayload>(okPayload) is { } ok)
                    {
                        onAuthenticated();
                        StateChanged?.Invoke("connected", null);
                        Authenticated?.Invoke(ok);
                    }
                    break;
            }
            await RaiseAsync(env, body);
        }
        return false;
    }

    private async Task RaiseAsync(Envelope env, byte[] raw)
    {
        var handler = MessageReceived;
        if (handler != null) await handler(env, Encoding.UTF8.GetString(raw));
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(ct))
                await SendAsync(Envelope.Create(MessageType.Ping, null, null), ct);
        }
        catch (OperationCanceledException) { }
    }

    // ------------------------------------------------------------------ sending

    /// <summary>Sends one envelope. Returns false when there is no live connection (caller may retry after reconnect).</summary>
    public async Task<bool> SendAsync(Envelope envelope, CancellationToken ct = default)
    {
        var stream = _stream;
        if (stream == null) return false;
        try { await WriteAsync(envelope, ct, stream); return true; }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { return false; }
    }

    private async Task WriteAsync(Envelope envelope, CancellationToken ct, NetworkStream? stream = null)
    {
        stream ??= _stream ?? throw new IOException("Not connected.");
        var frame = envelope.ToFrame();
        await _writeLock.WaitAsync(ct);                            // frames from several tasks must not interleave on the wire
        try { await FrameCodec.WriteFrameAsync(stream, frame, ct); }
        finally { _writeLock.Release(); }
    }

    // ------------------------------------------------------------------ shutdown

    public async Task DisconnectAsync()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        if (_loop != null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* ignore */ }
        }
        _stream = null;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
