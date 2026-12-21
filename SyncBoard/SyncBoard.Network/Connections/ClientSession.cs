using System.Net;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Options;
using SyncBoard.Core.Protocol;
using SyncBoard.Core.Security;
using SyncBoard.Network.Rooms;

namespace SyncBoard.Network.Connections;

/// <summary>What a session needs from its transport (the TCP handler implements this).</summary>
public interface IClientSender
{
    /// <summary>Queue an already-framed message. Never blocks. Returns false if the client was too slow and got disconnected.</summary>
    bool TrySend(byte[] frame);
    void Close(string reason);
}

/// <summary>
/// The authenticated context of ONE connection: who it is, which room it is in, and its UDP endpoint.
/// Every handler receives this object - there is no global "current room" anywhere in the server.
/// </summary>
public sealed class ClientSession
{
    private IPEndPoint? _udpEndPoint;
    private long _lastUdpTicks = Environment.TickCount64;

    public ClientSession(Guid userId, string displayName, RoomRole role, RoomRuntime room, IClientSender sender, NetworkOptions options)
    {
        UserId = userId;
        DisplayName = displayName;
        Role = role;
        Room = room;
        Sender = sender;
        UdpToken = SecretHasher.NewToken(16);
        UdpLimiter = new TokenBucket(options.UdpMaxPerSecond, options.UdpBurst);
        OpLimiter = new TokenBucket(options.OpsMaxPerSecond, options.OpsBurst);
    }

    public string ConnectionId { get; } = Guid.NewGuid().ToString("N");
    public Guid UserId { get; }
    public string DisplayName { get; }
    public RoomRole Role { get; }
    public RoomRuntime Room { get; }
    public string RoomCode => Room.Code;
    public IClientSender Sender { get; }
    public DateTime ConnectedAtUtc { get; } = DateTime.UtcNow;

    /// <summary>Secret handed to the client over TCP; required to bind a UDP endpoint to this session.</summary>
    public string UdpToken { get; }
    public TokenBucket UdpLimiter { get; }
    public TokenBucket OpLimiter { get; }
    /// <summary>Last accepted UDP sequence per UdpMessageType (stale / reordered datagrams are dropped).</summary>
    public long[] LastUdpSequence { get; } = new long[Enum.GetValues<UdpMessageType>().Length];

    public IPEndPoint? UdpEndPoint
    {
        get => Volatile.Read(ref _udpEndPoint);
        set => Volatile.Write(ref _udpEndPoint, value);
    }

    public long LastUdpTicks => Interlocked.Read(ref _lastUdpTicks);
    public void TouchUdp() => Interlocked.Exchange(ref _lastUdpTicks, Environment.TickCount64);

    public bool Send(Envelope envelope) => Sender.TrySend(envelope.ToFrame());
}
