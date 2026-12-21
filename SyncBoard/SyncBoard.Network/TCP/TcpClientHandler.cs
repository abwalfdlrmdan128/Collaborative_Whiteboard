using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SyncBoard.Core.DTOs;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Options;
using SyncBoard.Core.Protocol;
using SyncBoard.Network.Connections;

namespace SyncBoard.Network.TCP;

/// <summary>
/// Owns ONE accepted TCP connection:
///   * a read loop (this method) that reads length-prefixed frames, parses them and hands them to <see cref="TcpMessageHandler"/>;
///   * a separate writer task that drains a bounded Channel of outgoing frames.
/// Splitting reading and writing means a slow receiver can never block the room lock or other clients:
/// if its outgoing queue overflows it is simply disconnected (it will reconnect and re-sync from the server).
/// </summary>
public sealed class TcpClientHandler : IClientSender
{
    private readonly TcpClient _client;
    private readonly NetworkOptions _options;
    private readonly TcpMessageHandler _messages;
    private readonly TcpConnectionManager _manager;
    private readonly ILogger _log;
    private readonly Channel<byte[]> _outgoing;
    private CancellationTokenSource? _cts;
    private volatile string? _closeReason;

    public TcpClientHandler(long id, TcpClient client, NetworkOptions options, TcpMessageHandler messages,
        TcpConnectionManager manager, ILogger log)
    {
        Id = id;
        _client = client;
        _options = options;
        _messages = messages;
        _manager = manager;
        _log = log;
        _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(options.MaxOutgoingQueue)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait         // TryWrite returns false when full -> slow consumer
        });
    }

    public long Id { get; }

    // ----------------------------------------------------------------- IClientSender

    public bool TrySend(byte[] frame)
    {
        if (_outgoing.Writer.TryWrite(frame)) return true;
        Close("outgoing queue full (slow consumer) or connection closing");
        return false;
    }

    public void Close(string reason)
    {
        _closeReason ??= reason;
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    // ----------------------------------------------------------------- main loop

    public async Task RunAsync(CancellationToken serverToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        var ct = _cts.Token;
        ClientSession? session = null;
        Task writer = Task.CompletedTask;
        string remote = _client.Client.RemoteEndPoint?.ToString() ?? "?";

        try
        {
            var stream = _client.GetStream();
            writer = Task.Run(() => WriterLoopAsync(stream, ct), CancellationToken.None);
            int malformed = 0;

            while (!ct.IsCancellationRequested)
            {
                // Before authentication a client gets a short deadline; afterwards it must at least Ping within the idle timeout.
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(session == null ? _options.AuthTimeoutSeconds : _options.TcpIdleTimeoutSeconds));

                byte[]? body;
                try { body = await FrameCodec.ReadFrameAsync(stream, _options.MaxTcpMessageBytes, readCts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _closeReason ??= session == null ? "authentication timeout" : "idle timeout";
                    break;
                }

                if (body == null) { _closeReason ??= "peer closed the connection"; break; }

                Envelope? envelope;
                try { envelope = ProtocolJson.Deserialize<Envelope>(body); }
                catch (JsonException) { envelope = null; }

                if (envelope == null)
                {
                    if (++malformed >= 3) { _closeReason ??= "too many malformed messages"; break; }
                    TrySend(Envelope.Create(MessageType.Error, null, null, new ErrorPayload("Malformed message.")).ToFrame());
                    continue;
                }

                if (session == null)
                {
                    session = await _messages.AuthenticateAsync(this, envelope, ct);
                    if (session == null) { _closeReason ??= "authentication failed"; break; }
                }
                else
                {
                    await _messages.HandleAsync(session, envelope, ct);
                }
            }
        }
        catch (OperationCanceledException) { /* closed by us or by server shutdown */ }
        catch (InvalidDataException ex) { _log.LogWarning("Client {Id} sent an invalid frame: {Message}", Id, ex.Message); }
        catch (EndOfStreamException) { _closeReason ??= "peer closed mid-frame"; }
        catch (IOException) { _closeReason ??= "connection lost"; }
        catch (SocketException) { _closeReason ??= "connection lost"; }
        catch (Exception ex) { _log.LogError(ex, "Unhandled error in client handler {Id}", Id); }
        finally
        {
            // Let queued frames (e.g. AuthFail) reach the peer, but never wait long.
            _outgoing.Writer.TryComplete();
            try { await writer.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }

            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            if (session != null) _messages.OnDisconnected(session);
            _manager.Untrack(this);
            _client.Dispose();
            _cts.Dispose();
            _log.LogDebug("Client {Id} ({Remote}) disconnected: {Reason}", Id, remote, _closeReason ?? "closed");
        }
    }

    private async Task WriterLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _outgoing.Reader.ReadAllAsync(ct))
            {
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeCts.CancelAfter(TimeSpan.FromSeconds(_options.TcpWriteTimeoutSeconds));
                await FrameCodec.WriteFrameAsync(stream, frame, writeCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            _outgoing.Writer.TryComplete();
            Close("writer stopped");                      // if we cannot write anymore, the connection is useless
        }
    }
}
