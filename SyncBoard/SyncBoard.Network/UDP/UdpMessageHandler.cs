using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Options;
using SyncBoard.Core.Protocol;
using SyncBoard.Core.Validation;
using SyncBoard.Network.Connections;

namespace SyncBoard.Network.UDP;

/// <summary>
/// Validates incoming datagrams and relays them to the other members of the sender's room.
///
/// Trust model:
///   1. The user authenticates over TCP and receives (connectionId, udpToken).
///   2. The agent sends a UDP Register datagram containing them. If they match a live TCP session, the datagram's
///      source ip:port is bound to that session.
///   3. Every later datagram is identified ONLY by its source endpoint. roomId/senderId inside the datagram are ignored
///      and overwritten with the values of the authenticated session before forwarding.
/// </summary>
public sealed class UdpMessageHandler
{
    private static readonly HashSet<string> Tools = new() { "pen", "eraser", "line", "rectangle", "circle" };
    private static readonly HashSet<string> Phases = new() { "start", "move", "end" };

    private readonly ConnectionManager _connections;
    private readonly UdpClientManager _udp;
    private readonly UdpOutbox _outbox;
    private readonly NetworkOptions _options;
    private readonly ILogger<UdpMessageHandler> _log;

    private long _malformed, _unregistered, _rateLimited, _stale, _forwarded;

    public UdpMessageHandler(ConnectionManager connections, UdpClientManager udp, UdpOutbox outbox,
        IOptions<NetworkOptions> options, ILogger<UdpMessageHandler> log)
    {
        _connections = connections;
        _udp = udp;
        _outbox = outbox;
        _options = options.Value;
        _log = log;
    }

    public long Malformed => Interlocked.Read(ref _malformed);
    public long Unregistered => Interlocked.Read(ref _unregistered);
    public long RateLimited => Interlocked.Read(ref _rateLimited);
    public long Stale => Interlocked.Read(ref _stale);
    public long Forwarded => Interlocked.Read(ref _forwarded);

    public void Handle(byte[] buffer, IPEndPoint remote)
    {
        UdpMessage? msg;
        try { msg = ProtocolJson.Deserialize<UdpMessage>(buffer); }
        catch (JsonException) { Interlocked.Increment(ref _malformed); return; }
        if (msg == null) { Interlocked.Increment(ref _malformed); return; }

        if (msg.Type == UdpMessageType.Register) { HandleRegister(msg, remote); return; }

        // ---- everything else must come from an endpoint that was registered through an authenticated TCP session ----
        if (!_udp.TryGetSession(remote, out var session)) { Interlocked.Increment(ref _unregistered); return; }
        session.TouchUdp();

        if (msg.Type is not (UdpMessageType.CursorMove or UdpMessageType.CursorLeave or
                             UdpMessageType.DrawingPreview or UdpMessageType.UserPresence))
        { Interlocked.Increment(ref _malformed); return; }

        if (!session.UdpLimiter.TryTake()) { Interlocked.Increment(ref _rateLimited); return; }

        // Stale / reordered datagram? (UDP gives no ordering guarantee; only the newest cursor position matters.)
        int idx = (int)msg.Type;
        if (msg.Sequence <= session.LastUdpSequence[idx]) { Interlocked.Increment(ref _stale); return; }

        if (!IsValid(msg)) { Interlocked.Increment(ref _malformed); return; }
        session.LastUdpSequence[idx] = msg.Sequence;

        // Rebuild the datagram from trusted data instead of echoing the client's version.
        var forward = new UdpMessage
        {
            Type = msg.Type,
            RoomId = session.RoomCode,
            SenderId = session.UserId.ToString("N"),
            SenderName = session.DisplayName,
            Sequence = msg.Sequence,
            X = msg.X, Y = msg.Y,
            StrokeId = msg.StrokeId, Phase = msg.Phase, Tool = msg.Tool, Color = msg.Color,
            LineWidth = msg.LineWidth, Points = msg.Points, State = msg.State
        };
        var bytes = forward.ToBytes();
        if (bytes.Length > _options.MaxUdpDatagramBytes) { Interlocked.Increment(ref _malformed); return; }

        foreach (var peer in session.Room.Sessions)
        {
            if (ReferenceEquals(peer, session)) continue;
            if (peer.UdpEndPoint is { } target)
            {
                _outbox.Enqueue(bytes, target);
                Interlocked.Increment(ref _forwarded);
            }
        }
    }

    private void HandleRegister(UdpMessage msg, IPEndPoint remote)
    {
        if (string.IsNullOrEmpty(msg.ConnectionId) || string.IsNullOrEmpty(msg.Token) ||
            !_connections.TryGet(msg.ConnectionId, out var session) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(msg.Token), Encoding.UTF8.GetBytes(session.UdpToken)))
        {
            Interlocked.Increment(ref _unregistered);       // silently ignore: do not help an attacker probe tokens
            return;
        }

        _udp.Register(session, remote);
        session.LastUdpSequence.AsSpan().Clear();            // a (re)registration starts a fresh sequence space
        var ack = new UdpMessage
        {
            Type = UdpMessageType.RegisterAck,
            ConnectionId = session.ConnectionId,
            RoomId = session.RoomCode,
            SenderId = session.UserId.ToString("N")
        };
        _outbox.Enqueue(ack.ToBytes(), UdpClientManager.Normalize(remote));
    }

    private bool IsValid(UdpMessage m)
    {
        const double Max = PayloadValidator.MaxCoordinate;
        switch (m.Type)
        {
            case UdpMessageType.CursorMove:
                return m.X is { } x && m.Y is { } y && Math.Abs(x) <= Max && Math.Abs(y) <= Max;

            case UdpMessageType.CursorLeave:
                return true;

            case UdpMessageType.UserPresence:
                return m.State is "active" or "idle";

            case UdpMessageType.DrawingPreview:
                if (m.Phase == null || !Phases.Contains(m.Phase)) return false;
                if (m.StrokeId == null || m.StrokeId.Length is < 1 or > 40) return false;
                if (m.Tool == null || !Tools.Contains(m.Tool)) return false;
                if (m.Color != null && !PayloadValidator.IsValidColor(m.Color)) return false;
                if (m.LineWidth is { } w && (w < 1 || w > 60)) return false;
                if (m.Points != null)
                {
                    if (m.Points.Length > 60 || m.Points.Length % 2 != 0) return false;
                    foreach (var p in m.Points) if (double.IsNaN(p) || Math.Abs(p) > Max) return false;
                }
                return true;

            default:
                return false;
        }
    }

    /// <summary>Tell a room that a user's UDP endpoint timed out (so remote cursors disappear).</summary>
    public void AnnounceEndpointLost(ClientSession lost)
    {
        var bytes = new UdpMessage
        {
            Type = UdpMessageType.CursorLeave,
            RoomId = lost.RoomCode,
            SenderId = lost.UserId.ToString("N"),
            SenderName = lost.DisplayName,
            Sequence = long.MaxValue
        }.ToBytes();
        foreach (var peer in lost.Room.Sessions)
            if (!ReferenceEquals(peer, lost) && peer.UdpEndPoint is { } target) _outbox.Enqueue(bytes, target);
    }
}
