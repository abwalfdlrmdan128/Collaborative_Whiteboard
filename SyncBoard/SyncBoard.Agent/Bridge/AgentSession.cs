using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SyncBoard.Agent.TCP;
using SyncBoard.Agent.UDP;
using SyncBoard.Core.DTOs;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Protocol;

namespace SyncBoard.Agent.Bridge;

/// <summary>
/// One browser tab connected to the agent. It owns the TCP and UDP services for that tab and translates between
/// the browser's small JSON commands and the server's TCP/UDP protocols.
///
/// Browser -> agent:  hello | op | cursor | cursorLeave | preview | presence | requestState | leave | ping
/// Agent -> browser:  {channel:"agent", ...}  status / ready / helloFailed
///                    {channel:"tcp",   envelope:{...}}  every server TCP message
///                    {channel:"udp",   message:{...}}   every relayed UDP datagram
/// </summary>
public sealed class AgentSession : IAsyncDisposable
{
    private readonly WebSocket _ws;
    private readonly AgentOptions _options;
    private readonly string _pairingCode;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly Channel<string> _toBrowser = Channel.CreateBounded<string>(new BoundedChannelOptions(4096)
    { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly CancellationTokenSource _cts = new();

    private TcpClientService? _tcp;
    private UdpClientService? _udp;
    private AuthOkPayload? _me;
    private string _tcpState = "none", _udpState = "none";
    private bool _helloDone;
    private volatile bool _closeAfterFlush;

    public AgentSession(WebSocket ws, AgentOptions options, string pairingCode, ILoggerFactory loggers)
    {
        _ws = ws;
        _options = options;
        _pairingCode = pairingCode;
        _loggers = loggers;
        _log = loggers.CreateLogger<AgentSession>();
    }

    public async Task RunAsync(CancellationToken serverToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken, _cts.Token);
        var ct = linked.Token;
        var writer = Task.Run(() => WriterLoopAsync(ct), CancellationToken.None);

        try
        {
            // The browser must say hello (with the pairing code) quickly, otherwise we drop it.
            using var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            helloTimeout.CancelAfter(TimeSpan.FromSeconds(10));

            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var text = await ReceiveTextAsync(_helloDone ? ct : helloTimeout.Token);
                if (text == null) break;
                await HandleBrowserMessageAsync(text, ct);
                if (_cts.IsCancellationRequested || _closeAfterFlush) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex) { _log.LogError(ex, "Browser session failed."); }
        finally
        {
            _toBrowser.Writer.TryComplete();
            try { await writer.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            await DisposeAsync();
        }
    }

    public void Close() { try { _cts.Cancel(); } catch (ObjectDisposedException) { } }

    // ------------------------------------------------------------------ browser -> agent

    private async Task HandleBrowserMessageAsync(string text, CancellationToken ct)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException) { return; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String) return;
            var type = typeEl.GetString();

            if (type == "ping") { Post(new { channel = "agent", type = "pong" }); return; }

            if (type == "hello")
            {
                if (_helloDone) return;
                string? code = root.TryGetProperty("pairingCode", out var c) ? c.GetString() : null;
                string? ticket = root.TryGetProperty("ticket", out var t) ? t.GetString() : null;
                if (!PairingCode.Matches(_pairingCode, code))
                {
                    Post(new { channel = "agent", type = "helloFailed", reason = "bad-pairing-code" });
                    _closeAfterFlush = true;                           // wrong code: send the explanation, then drop the connection
                    return;
                }
                if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 256)
                {
                    Post(new { channel = "agent", type = "helloFailed", reason = "missing-ticket" });
                    _closeAfterFlush = true;
                    return;
                }
                _helloDone = true;
                StartServices(ticket);
                Post(new { channel = "agent", type = "ready", version = "1.0" });
                return;
            }

            if (!_helloDone) { Close(); return; }                      // anything before hello (and the code) is refused

            switch (type)
            {
                case "op": await HandleOpAsync(root, ct); break;
                case "tcpPing":
                {
                    var pingId = root.TryGetProperty("messageId", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null;
                    if (_tcp != null) await _tcp.SendAsync(Envelope.Create(MessageType.Ping, _me?.RoomCode, _me?.UserId, messageId: pingId), ct);
                    break;
                }
                case "requestState": if (_tcp != null) await _tcp.SendAsync(Envelope.Create(MessageType.RequestState, _me?.RoomCode, _me?.UserId), ct); break;
                case "leave":
                    if (_tcp != null) await _tcp.SendAsync(Envelope.Create(MessageType.Leave, _me?.RoomCode, _me?.UserId), ct);
                    Close();
                    break;
                case "cursor":
                    if (_udp != null && TryNumber(root, "x", out var x) && TryNumber(root, "y", out var y))
                        await _udp.SendAsync(new UdpMessage { Type = UdpMessageType.CursorMove, X = x, Y = y }, ct);
                    break;
                case "cursorLeave":
                    if (_udp != null) await _udp.SendAsync(new UdpMessage { Type = UdpMessageType.CursorLeave }, ct);
                    break;
                case "presence":
                    if (_udp != null) await _udp.SendAsync(new UdpMessage { Type = UdpMessageType.UserPresence, State = root.TryGetProperty("state", out var s) ? s.GetString() : "active" }, ct);
                    break;
                case "preview":
                    if (_udp != null) await _udp.SendAsync(ParsePreview(root), ct);
                    break;
            }
        }
    }

    private async Task HandleOpAsync(JsonElement root, CancellationToken ct)
    {
        if (_tcp == null || _me == null) return;
        if (!root.TryGetProperty("messageType", out var mt) || mt.ValueKind != JsonValueKind.String ||
            !Enum.TryParse<MessageType>(mt.GetString(), out var type) || !type.IsDrawingOperation()) return;
        var messageId = root.TryGetProperty("messageId", out var id) ? id.GetString() : null;
        if (string.IsNullOrEmpty(messageId)) return;

        JsonElement? payload = root.TryGetProperty("payload", out var p) ? p.Clone() : null;
        var env = Envelope.Create(type, _me.RoomCode, _me.UserId, payload, messageId);
        if (!await _tcp.SendAsync(env, ct))
            Post(new { channel = "agent", type = "sendFailed", messageId });   // browser keeps it pending and resends after reconnect
    }

    private static UdpMessage ParsePreview(JsonElement root)
    {
        var m = new UdpMessage { Type = UdpMessageType.DrawingPreview };
        if (root.TryGetProperty("strokeId", out var s)) m.StrokeId = s.GetString();
        if (root.TryGetProperty("phase", out var ph)) m.Phase = ph.GetString();
        if (root.TryGetProperty("tool", out var t)) m.Tool = t.GetString();
        if (root.TryGetProperty("color", out var c)) m.Color = c.GetString();
        if (root.TryGetProperty("lineWidth", out var w) && w.TryGetDouble(out var lw)) m.LineWidth = lw;
        if (root.TryGetProperty("points", out var pts) && pts.ValueKind == JsonValueKind.Array)
            m.Points = pts.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number).Select(e => e.GetDouble()).Take(60).ToArray();
        return m;
    }

    private static bool TryNumber(JsonElement root, string name, out double value)
    {
        value = 0;
        return root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out value);
    }

    // ------------------------------------------------------------------ services -> browser

    private void StartServices(string ticket)
    {
        _udp = new UdpClientService(_options.ServerHost, _options.UdpPort, _loggers.CreateLogger<UdpClientService>());
        _tcp = new TcpClientService(_options.ServerHost, _options.TcpPort, ticket, _options.MaxServerFrameBytes, _loggers.CreateLogger<TcpClientService>());

        _udp.StateChanged += state => { _udpState = state; PostStatus(null); };
        _udp.MessageReceived += msg => PostRaw($"{{\"channel\":\"udp\",\"message\":{ProtocolJson.Serialize(msg)}}}");

        _tcp.StateChanged += (state, detail) =>
        {
            _tcpState = state;
            if (state is "reconnecting" or "connecting" or "authFailed" or "disconnected") _udpState = "none";
            PostStatus(detail);
        };
        _tcp.MessageReceived += (env, raw) =>
        {
            PostRaw($"{{\"channel\":\"tcp\",\"envelope\":{raw}}}");
            return Task.CompletedTask;
        };
        _tcp.Authenticated += me =>
        {
            _me = me;
            _ = _udp.BindSessionAsync(me.ConnectionId, me.UdpToken, me.RoomCode, me.UserId, me.UdpPort);
        };
        _tcp.Start();
    }

    private void PostStatus(string? detail) => Post(new { channel = "agent", type = "status", tcp = _tcpState, udp = _udpState, detail });

    private void Post(object message) => PostRaw(ProtocolJson.Serialize(message));

    private void PostRaw(string json)
    {
        if (!_toBrowser.Writer.TryWrite(json)) Close();              // browser is not reading: drop the session
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var json in _toBrowser.Reader.ReadAllAsync(ct))
            {
                if (_ws.State != WebSocketState.Open) break;
                await _ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------ WebSocket helpers

    private async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await _ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            if (ms.Length > _options.MaxBrowserMessageBytes)
            {
                await _ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too large", CancellationToken.None);
                return null;
            }
            if (result.EndOfMessage) break;
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        if (_tcp != null) await _tcp.DisposeAsync();
        if (_udp != null) await _udp.DisposeAsync();
        try
        {
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", new CancellationTokenSource(1000).Token);
        }
        catch { }
        _ws.Dispose();
    }
}
