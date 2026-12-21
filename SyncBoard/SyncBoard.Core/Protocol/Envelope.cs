using System.Text.Json;
using SyncBoard.Core.Enums;

namespace SyncBoard.Core.Protocol;

/// <summary>
/// The JSON message that travels inside one TCP frame.
/// <c>RoomId</c> / <c>SenderId</c> sent by clients are never trusted: the server overwrites them from the authenticated session.
/// </summary>
public sealed class Envelope
{
    public string MessageId { get; set; } = Guid.NewGuid().ToString("N");
    public MessageType MessageType { get; set; }
    public string? RoomId { get; set; }
    public string? SenderId { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    /// <summary>Room-level sequence number assigned by the server to committed operations.</summary>
    public long? Sequence { get; set; }
    public JsonElement? Payload { get; set; }

    public static Envelope Create(MessageType type, string? roomId, string? senderId,
        object? payload = null, string? messageId = null, long? sequence = null)
    {
        var e = new Envelope
        {
            MessageType = type,
            RoomId = roomId,
            SenderId = senderId,
            Sequence = sequence,
            Timestamp = DateTime.UtcNow
        };
        if (messageId != null) e.MessageId = messageId;
        if (payload is JsonElement je) e.Payload = je;
        else if (payload != null) e.Payload = ProtocolJson.ToElement(payload);
        return e;
    }

    /// <summary>Serialize and wrap in a length-prefixed frame, ready to be written to a socket.</summary>
    public byte[] ToFrame() => FrameCodec.BuildFrame(ProtocolJson.SerializeToUtf8(this));
}
