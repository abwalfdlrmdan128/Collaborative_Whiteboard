using System.Net;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SyncBoard.Agent.Bridge;

/// <summary>
/// The local bridge: a WebSocket server on 127.0.0.1 ONLY. It exists purely so a browser (which cannot open raw
/// TCP/UDP sockets) can talk to this agent; the agent in turn speaks TCP + UDP to the central server.
///
/// Protection against other local software and other websites:
///   1. bound to the loopback interface only (never reachable from the network);
///   2. the request must really come from a loopback address;
///   3. the WebSocket handshake's Origin header must be in the configured allow-list (a malicious website open in the
///      same browser has a different Origin and is rejected - browsers do not let pages forge it);
///   4. the first message must contain the pairing code shown in this console.
/// </summary>
public sealed class LocalWebSocketServer
{
    private readonly AgentOptions _options;
    private readonly string _pairingCode;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private AgentSession? _current;

    public LocalWebSocketServer(IOptions<AgentOptions> options, string pairingCode, ILoggerFactory loggers)
    {
        _options = options.Value;
        _pairingCode = pairingCode;
        _loggers = loggers;
        _log = loggers.CreateLogger<LocalWebSocketServer>();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{_options.LocalPort}/");     // loopback only
        listener.Start();
        _log.LogInformation("Local bridge listening on ws://127.0.0.1:{Port}/ws", _options.LocalPort);

        using var reg = ct.Register(() => { try { listener.Stop(); } catch { } });
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception) when (ct.IsCancellationRequested) { break; }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                _ = Task.Run(() => HandleAsync(ctx, ct), CancellationToken.None);
            }
        }
        finally
        {
            lock (_gate) _current?.Close();
            listener.Close();
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var req = ctx.Request;
            if (!IPAddress.IsLoopback(req.RemoteEndPoint.Address)) { Reject(ctx, 403); return; }
            if (!req.IsWebSocketRequest || req.Url?.AbsolutePath != "/ws") { Reject(ctx, 404); return; }

            var origin = req.Headers["Origin"];
            bool originOk = origin == null
                ? _options.AllowMissingOrigin
                : _options.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
            if (!originOk)
            {
                _log.LogWarning("Rejected WebSocket connection from disallowed origin '{Origin}'.", origin ?? "(none)");
                Reject(ctx, 403);
                return;
            }

            var wsContext = await ctx.AcceptWebSocketAsync(subProtocol: null, receiveBufferSize: 16 * 1024, keepAliveInterval: TimeSpan.FromSeconds(30));
            var session = new AgentSession(wsContext.WebSocket, _options, _pairingCode, _loggers);

            lock (_gate)
            {
                _current?.Close();                  // one active browser tab per agent: a new tab replaces the old one
                _current = session;
            }
            _log.LogInformation("Browser connected (origin {Origin}).", origin ?? "(none)");
            await session.RunAsync(ct);
            _log.LogInformation("Browser disconnected.");
            lock (_gate) { if (ReferenceEquals(_current, session)) _current = null; }
        }
        catch (Exception ex) when (ex is HttpListenerException or WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            _log.LogDebug("Bridge connection ended: {Message}", ex.Message);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Unexpected bridge error.");
        }
    }

    private static void Reject(HttpListenerContext ctx, int status)
    {
        try { ctx.Response.StatusCode = status; ctx.Response.Close(); } catch { }
    }
}
