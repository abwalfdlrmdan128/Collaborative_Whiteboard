using SyncBoard.Core.Enums;

namespace SyncBoard.Core.Entities;

public class RoomMember
{
    public long Id { get; set; }
    public Guid RoomId { get; set; }
    public Guid UserId { get; set; }
    public DateTime JoinedAt { get; set; }
    public RoomRole Role { get; set; }

    public Room? Room { get; set; }
    public User? User { get; set; }
}
