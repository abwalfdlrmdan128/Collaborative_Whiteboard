namespace SyncBoard.Core.Entities;

public class BoardSnapshot
{
    public long Id { get; set; }
    public Guid RoomId { get; set; }
    /// <summary>Serialized <see cref="Board.BoardSnapshotData"/> (JSON).</summary>
    public string SnapshotData { get; set; } = "{}";
    public long LastSequenceNumber { get; set; }
    public DateTime CreatedAt { get; set; }

    public Room? Room { get; set; }
}
