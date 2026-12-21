namespace SyncBoard.Core.Entities;

public class User
{
    public Guid Id { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }

    public ICollection<RoomMember> Memberships { get; set; } = new List<RoomMember>();
}
