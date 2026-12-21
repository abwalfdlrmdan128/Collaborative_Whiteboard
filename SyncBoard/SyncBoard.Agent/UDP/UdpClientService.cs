using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Protocol;

namespace SyncBoard.Agent.UDP;

/// <summary>
/// The agent's UDP side (<see cref="UdpClient"/>): independent from TCP. It registers its endpoint with the server
/// (proving identity with the connectionId + token received over TCP), keeps the registration alive with a periodic
/// heartbeat, sends cursor/preview datagrams and receives other users' datagrams. UDP is lossy and unordered, so every
/// outgoing datagram carries a sequence number and the browser drops stale ones.
/// </summary>
public sealed class UdpClientService : IAsyncDisposable
{
    private readonly string _serverHost;
    private readonly int _configuredPort;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private IPEndPoint? _server;
    private CancellationTokenSource? _registerCts;
    private string? _connectionId, _token, _roomCode, _userId;
    private long _sequence;
    private long _lastAckTicks;
    private volatile bool _registered;

    public UdpClientService(string serverHost, int configuredPort, ILogger log)
    {
        _serverHost = serverHost;
        _configuredPort = configuredPort;
        _log = log;
    }

    /// <summary>none | registering | ready | degraded</summary>
    public event Action<string>? StateChanged;
    public event Action<UdpMessage>? MessageReceived;

    public bool IsReady => _registered;

    /// <summary>(Re)start registration for a freshly authenticated TCP session. Called again after every TCP reconnect.</summary>
    public async Task BindSessionAsync(string connectionId, string token, string roomCode, string userId, int advertisedUdpPort)
    {
        _registerCts?.Cancel();
        _registered = false;
        _connectionId = connectionId;
        _token = token;
        _roomCode = roomCode;
        _userId = userId;
        Interlocked.Exchange(ref _sequence, 0);

        int port = _configuredPort > 0 ? _configuredPort : advertisedUdpPort;
        var address = (await Dns.GetHostAddressesAsync(_serverHost))
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).First();
        _server = new IPEndPoint(address, port);

        if (_udp == null)
        {
            // Bind explicitly to an ephemeral local port BEFORE the receive loop starts. (An unbound UdpClient only gets its
            // port at the first send, and a ReceiveAsync issued earlier would throw and silently kill the loop.)
            var any = address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
            _udp = new UdpClient(new IPEndPoint(any, 0));
            _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        }

        _registerCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _ = Task.Run(() => RegisterLoopAsync(_registerCts.Token));
    }

    // ------------------------------------------------------------------ registration + heartbeat

    private async Task RegisterLoopAsync(CancellationToken ct)
    {
        StateChanged?.Invoke("registering");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Register doubles as the heartbeat: the server refreshes the endpoint's liveness (and re-binds it after NAT changes).
                await SendRawAsync(new UdpMessage { Type = UdpMessageType.Register, ConnectionId = _connectionId, Token = _token, Sequence = 0 }, ct);

                bool acked = _registered;
                await Task.Delay(acked ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1), ct);

                if (_registered && Environment.TickCount64 - Interlocked.Read(ref _lastAckTicks) > 15_000)
                {
                    _registered = false;                            // server stopped answering: show "degraded", keep trying
                    StateChanged?.Invoke("degraded");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.LogWarning("UDP registration loop ended: {Message}", ex.Message); }
    }

    // ------------------------------------------------------------------ receive

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var udp = _udp!;
                var result = await udp.ReceiveAsync(ct);
                // Ignore anything that does not come from the server we registered with (spoofed / stray packets).
                if (_server == null || !result.RemoteEndPoint.Address.Equals(_server.Address) || result.RemoteEndPoint.Port != _server.Port) continue;

                UdpMessage? msg;
                try { msg = ProtocolJson.Deserialize<UdpMessage>(result.Buffer); }
                catch (JsonException) { continue; }
                if (msg == null) continue;

                if (msg.Type == UdpMessageType.RegisterAck)
                {
                    Interlocked.Exchange(ref _lastAckTicks, Environment.TickCount64);
                    if (!_registered) { _registered = true; StateChanged?.Invoke("ready"); }
                    continue;
                }
                MessageReceived?.Invoke(msg);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { /* e.g. ICMP unreachable while the server is down: keep going */ await Task.Delay(200, CancellationToken.None); }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                // Never let the receive loop die: a stray bad datagram or transient error must not silence UDP for the session.
                _log.LogDebug("UDP receive error: {Message}", ex.Message);
                await Task.Delay(200, CancellationToken.None);
            }
        }
    }

    // ------------------------------------------------------------------ send

    /// <summary>Send an application datagram (cursor, preview, presence). Silently skipped until registered: it is lossy by design.</summary>
    public async Task SendAsync(UdpMessage message, CancellationToken ct = default)
    {
        if (!_registered) return;
        message.RoomId = _roomCode;
        message.SenderId = _userId;
        message.Sequence = Interlocked.Increment(ref _sequence);
        await SendRawAsync(message, ct);
    }

    private async Task SendRawAsync(UdpMessage message, CancellationToken ct)
    {
        var udp = _udp;
        var server = _server;
        if (udp == null || server == null) return;
        var bytes = message.ToBytes();
        if (bytes.Length > 1200) return;                            // would exceed the server's datagram limit
        try { await udp.SendAsync(bytes, bytes.Length, server); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _registerCts?.Cancel();
        _udp?.Dispose();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
