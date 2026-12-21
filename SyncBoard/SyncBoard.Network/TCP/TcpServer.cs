using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncBoard.Core.Options;
using SyncBoard.Network.Connections;

namespace SyncBoard.Network.TCP;

/// <summary>
/// The central TCP server, hosted as a BackgroundService (starts/stops with the web host).
/// Uses <see cref="TcpListener"/> + one <see cref="TcpClientHandler"/> per accepted connection.
/// </summary>
public sealed class TcpServer : BackgroundService
{
    private readonly NetworkOptions _options;
    private readonly ServerEndpointInfo _endpoints;
    private readonly TcpMessageHandler _messages;
    private readonly TcpConnectionManager _connections;
    private readonly ILogger<TcpServer> _log;

    public TcpServer(IOptions<NetworkOptions> options, ServerEndpointInfo endpoints, TcpMessageHandler messages,
        TcpConnectionManager connections, ILogger<TcpServer> log)
    {
        _options = options.Value;
        _endpoints = endpoints;
        _messages = messages;
        _connections = connections;
        _log = log;
    }

    /// <summary>The port actually bound (useful when configured with port 0).</summary>
    public int LocalPort => _endpoints.TcpPort;

    private TcpListener? _listener;

    /// <summary>Bind the port during StartAsync so it is really open when the host finishes starting (and a port clash fails fast).</summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Parse(_options.BindAddress), _options.TcpPort);
        listener.Start(backlog: 256);
        _endpoints.TcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _log.LogInformation("TCP server listening on {Address}:{Port}", _options.BindAddress, _endpoints.TcpPort);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = _listener ?? throw new InvalidOperationException("TcpServer was not started.");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stoppingToken); }
                catch (OperationCanceledException) { break; }
                catch (SocketException ex)
                {
                    _log.LogWarning(ex, "Accept failed; continuing.");
                    continue;                                          // one bad accept must never stop the server
                }

                if (_connections.Count >= _options.MaxTcpConnections)
                {
                    _log.LogWarning("Connection limit reached; rejecting a client.");
                    client.Dispose();
                    continue;
                }

                client.NoDelay = true;                                  // drawing ops are tiny: don't wait for Nagle
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

                var handler = new TcpClientHandler(_connections.NextId(), client, _options, _messages, _connections, _log);
                _connections.Track(handler, Task.Run(() => handler.RunAsync(stoppingToken), CancellationToken.None));
            }
        }
        finally
        {
            listener.Stop();
            _log.LogInformation("TCP server stopped accepting; closing {Count} connection(s).", _connections.Count);
            await _connections.ShutdownAsync(TimeSpan.FromSeconds(5));
        }
    }
}
