namespace SyncBoard.Agent;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Host name / IP of the central SyncBoard socket server.</summary>
    public string ServerHost { get; set; } = "127.0.0.1";
    public int TcpPort { get; set; } = 9000;
    public int UdpPort { get; set; } = 9001;

    /// <summary>Port of the local WebSocket bridge (bound to 127.0.0.1 ONLY).</summary>
    public int LocalPort { get; set; } = 17001;

    /// <summary>Only pages served from these origins may talk to the agent (checked on the WebSocket handshake).</summary>
    public string[] AllowedOrigins { get; set; } = { "https://localhost:5003", "http://localhost:5002" };
    public bool AllowMissingOrigin { get; set; }

    /// <summary>Optional fixed pairing code; if empty one is generated and remembered per local port.</summary>
    public string? PairingCode { get; set; }

    public int MaxServerFrameBytes { get; set; } = 8 * 1024 * 1024;
    public int MaxBrowserMessageBytes { get; set; } = 1024 * 1024;
}
