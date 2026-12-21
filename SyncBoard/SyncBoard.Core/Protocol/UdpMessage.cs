using SyncBoard.Core.Enums;

namespace SyncBoard.Core.Protocol;

/// <summary>
/// A UDP datagram (JSON). Cursor/preview traffic is lossy by design; <c>Sequence</c> lets the receiver
/// drop stale or reordered datagrams. The server never trusts <c>RoomId</c>/<c>SenderId</c> from a datagram:
/// it identifies the sender by the registered UDP endpoint and stamps the real values before forwarding.
/// </summary>
public sealed class UdpMessage
{
    public UdpMessageType Type { get; set; }
    public string? RoomId { get; set; }
    public string? SenderId { get; set; }
    public string? SenderName { get; set; }
    public long Sequence { get; set; }

    // CursorMove
    public double? X { get; set; }
    public double? Y { get; set; }

    // Register / RegisterAck
    public string? ConnectionId { get; set; }
    public string? Token { get; set; }

    // DrawingPreview
    public string? StrokeId { get; set; }
    /// <summary>start | move | end</summary>
    public string? Phase { get; set; }
    public string? Tool { get; set; }
    public string? Color { get; set; }
    public double? LineWidth { get; set; }
    /// <summary>Flat [x0,y0,x1,y1,...]. Pen: new points since the last datagram. Shapes: [x0,y0,x1,y1].</summary>
    public double[]? Points { get; set; }

    // UserPresence
    /// <summary>active | idle</summary>
    public string? State { get; set; }

    public byte[] ToBytes() => ProtocolJson.SerializeToUtf8(this);
}
