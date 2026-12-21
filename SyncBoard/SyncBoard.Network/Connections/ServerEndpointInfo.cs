using SyncBoard.Core.Options;

namespace SyncBoard.Network.Connections;

/// <summary>The ports the socket servers are actually bound to (differs from config when port 0 = "any free port" is used).</summary>
public sealed class ServerEndpointInfo
{
    private int _tcpPort;
    private int _udpPort;
    public ServerEndpointInfo(NetworkOptions options) { _tcpPort = options.TcpPort; _udpPort = options.UdpPort; }
    public int TcpPort { get => Volatile.Read(ref _tcpPort); set => Volatile.Write(ref _tcpPort, value); }
    public int UdpPort { get => Volatile.Read(ref _udpPort); set => Volatile.Write(ref _udpPort, value); }
}
