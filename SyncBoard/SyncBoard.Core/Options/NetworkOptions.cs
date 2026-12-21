namespace SyncBoard.Core.Options;

/// <summary>Configuration of the central socket server (section "SyncBoard:Network").</summary>
public sealed class NetworkOptions
{
    public const string SectionName = "SyncBoard:Network";

    public string BindAddress { get; set; } = "0.0.0.0";
    /// <summary>0 = pick a free port (used by tests).</summary>
    public int TcpPort { get; set; } = 9000;
    public int UdpPort { get; set; } = 9001;

    public int MaxTcpConnections { get; set; } = 1000;
    /// <summary>Largest accepted TCP frame body (bytes). Larger frames close the connection.</summary>
    public int MaxTcpMessageBytes { get; set; } = 256 * 1024;
    /// <summary>Largest accepted UDP datagram (bytes). Larger datagrams are dropped.</summary>
    public int MaxUdpDatagramBytes { get; set; } = 1200;

    public int AuthTimeoutSeconds { get; set; } = 10;
    /// <summary>Disconnect a TCP client that sends nothing (not even Ping) for this long.</summary>
    public int TcpIdleTimeoutSeconds { get; set; } = 45;
    public int TcpWriteTimeoutSeconds { get; set; } = 15;
    public int MaxOutgoingQueue { get; set; } = 4096;

    /// <summary>A registered UDP endpoint with no datagram for this long is forgotten.</summary>
    public int UdpEndpointTimeoutSeconds { get; set; } = 20;

    public int SnapshotEveryNOperations { get; set; } = 100;
    public int MaxConnectionsPerRoom { get; set; } = 50;
    public int TicketLifetimeHours { get; set; } = 12;

    /// <summary>Server-side rate limit for UDP cursor/preview datagrams per client.</summary>
    public int UdpMaxPerSecond { get; set; } = 60;
    public int UdpBurst { get; set; } = 120;
    /// <summary>Server-side rate limit for committed TCP drawing operations per client.</summary>
    public int OpsMaxPerSecond { get; set; } = 30;
    public int OpsBurst { get; set; } = 60;
}
