using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncBoard.Core.Options;
using SyncBoard.Network.Connections;

namespace SyncBoard.Network.UDP;

/// <summary>
/// The central UDP server (BackgroundService) built on <see cref="UdpClient"/>.
/// Three cooperating loops:
///   receive  - reads datagrams, drops oversized ones, hands the rest to <see cref="UdpMessageHandler"/> (never blocks on sending);
///   send     - drains <see cref="UdpOutbox"/> and writes datagrams to their targets;
///   sweeper  - forgets UDP endpoints whose heartbeat stopped.
/// </summary>
public sealed class UdpServer : BackgroundService
{
    private readonly NetworkOptions _options;
    private readonly ServerEndpointInfo _endpoints;
    private readonly UdpMessageHandler _handler;
    private readonly UdpClientManager _clients;
    private readonly UdpOutbox _outbox;
    private readonly ILogger<UdpServer> _log;
    private long _oversized;

    public UdpServer(IOptions<NetworkOptions> options, ServerEndpointInfo endpoints, UdpMessageHandler handler,
        UdpClientManager clients, UdpOutbox outbox, ILogger<UdpServer> log)
    {
        _options = options.Value;
        _endpoints = endpoints;
        _handler = handler;
        _clients = clients;
        _outbox = outbox;
        _log = log;
    }

    public int LocalPort => _endpoints.UdpPort;
    public long OversizedDropped => Interlocked.Read(ref _oversized);

    private UdpClient? _udp;

    /// <summary>Bind the socket during StartAsync (see TcpServer for why).</summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Parse(_options.BindAddress), _options.UdpPort));
        _endpoints.UdpPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var udp = _udp ?? throw new InvalidOperationException("UdpServer was not started.");

        // On Windows an ICMP "port unreachable" (a client vanished) makes the NEXT receive throw WSAECONNRESET and can kill
        // the loop. SIO_UDP_CONNRESET turns that behaviour off.
        if (OperatingSystem.IsWindows())
        {
            try { udp.Client.IOControl(-1744830452, new byte[] { 0 }, null); } catch { /* best effort */ }
        }

        _log.LogInformation("UDP server listening on {Address}:{Port}", _options.BindAddress, _endpoints.UdpPort);

        var sender = Task.Run(() => SendLoopAsync(udp, stoppingToken), CancellationToken.None);
        var sweeper = Task.Run(() => SweepLoopAsync(stoppingToken), CancellationToken.None);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try { result = await udp.ReceiveAsync(stoppingToken); }
                catch (OperationCanceledException) { break; }
                catch (SocketException ex)
                {
                    _log.LogDebug("UDP receive error {Code}; continuing.", ex.SocketErrorCode);
                    continue;                                       // one bad datagram must never stop the server
                }
                catch (ObjectDisposedException) { break; }

                if (result.Buffer.Length > _options.MaxUdpDatagramBytes)
                {
                    Interlocked.Increment(ref _oversized);          // oversized datagram: drop it
                    continue;
                }

                try { _handler.Handle(result.Buffer, result.RemoteEndPoint); }
                catch (Exception ex) { _log.LogError(ex, "Unhandled error while processing a datagram."); }
            }
        }
        finally
        {
            try { await Task.WhenAll(sender, sweeper).WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
            _log.LogInformation("UDP server stopped.");
        }
    }

    private async Task SendLoopAsync(UdpClient udp, CancellationToken ct)
    {
        try
        {
            await foreach (var (data, target) in _outbox.Reader.ReadAllAsync(ct))
            {
                try { await udp.SendAsync(data, data.Length, target); }
                catch (SocketException) { /* target unreachable: UDP is best effort */ }
                catch (ObjectDisposedException) { break; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(_options.UdpEndpointTimeoutSeconds);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _options.UdpEndpointTimeoutSeconds / 4.0)));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                foreach (var lost in _clients.SweepExpired(Environment.TickCount64, timeout))
                {
                    _log.LogDebug("UDP endpoint of a user in room {Room} timed out.", lost.RoomCode);
                    _handler.AnnounceEndpointLost(lost);
                }
        }
        catch (OperationCanceledException) { }
    }
}
