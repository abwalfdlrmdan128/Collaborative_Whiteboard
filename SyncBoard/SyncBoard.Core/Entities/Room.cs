namespace SyncBoard.Core.Entities;

public class Room
{
    public Guid Id { get; set; }
    /// <summary>Public, unpredictable code such as SB-A82K91.</summary>
    public string RoomCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public Guid OwnerId { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>Private rooms require a passcode to join.</summary>
    public bool IsPrivate { get; set; }
    /// <summary>PBKDF2 hash ("iterations.salt.hash", base64) when <see cref="IsPrivate"/>.</summary>
    public string? PasscodeHash { get; set; }

    public User? Owner { get; set; }
    public ICollection<RoomMember> Members { get; set; } = new List<RoomMember>();
    public ICollection<DrawingOperation> Operations { get; set; } = new List<DrawingOperation>();
    public ICollection<BoardSnapshot> Snapshots { get; set; } = new List<BoardSnapshot>();
}
