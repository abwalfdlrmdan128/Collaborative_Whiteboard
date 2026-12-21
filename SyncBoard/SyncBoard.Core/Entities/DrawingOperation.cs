namespace SyncBoard.Core.Entities;

/// <summary>One committed entry of a room's ordered operation log.</summary>
public class DrawingOperation
{
    public long Id { get; set; }
    public Guid RoomId { get; set; }
    public Guid UserId { get; set; }
    /// <summary>Monotonically increasing per room (unique together with RoomId).</summary>
    public long SequenceNumber { get; set; }
    /// <summary>Name of <see cref="Enums.MessageType"/> (DrawLine, Undo, ...).</summary>
    public string OperationType { get; set; } = string.Empty;
    /// <summary>Raw JSON payload.</summary>
    public string Payload { get; set; } = "{}";
    /// <summary>The id the client gave the operation; used for duplicate protection after reconnects.</summary>
    public string? ClientMessageId { get; set; }
    public DateTime CreatedAt { get; set; }

    public Room? Room { get; set; }
    public User? User { get; set; }
}
