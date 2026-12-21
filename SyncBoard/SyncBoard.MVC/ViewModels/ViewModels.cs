using System.ComponentModel.DataAnnotations;
using SyncBoard.Core.Enums;

namespace SyncBoard.MVC.ViewModels;

public class CreateRoomViewModel
{
    [Required(ErrorMessage = "Please enter a display name.")]
    [StringLength(24, ErrorMessage = "Display name can be at most 24 characters.")]
    [Display(Name = "Display name")]
    public string DisplayName { get; set; } = string.Empty;

    [StringLength(60)]
    [Display(Name = "Room name (optional)")]
    public string? RoomName { get; set; }

    [StringLength(64, MinimumLength = 4, ErrorMessage = "Passcode must be 4-64 characters.")]
    [Display(Name = "Passcode (optional, makes the room private)")]
    public string? Passcode { get; set; }
}

public class JoinRoomViewModel
{
    [Required(ErrorMessage = "Please enter the room ID.")]
    [StringLength(16)]
    [Display(Name = "Room ID")]
    public string RoomCode { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please enter a display name.")]
    [StringLength(24, ErrorMessage = "Display name can be at most 24 characters.")]
    [Display(Name = "Display name")]
    public string DisplayName { get; set; } = string.Empty;

    [StringLength(64)]
    [Display(Name = "Passcode (if the room is private)")]
    public string? Passcode { get; set; }

    public string? RoomName { get; set; }
    public bool RoomIsPrivate { get; set; }
}

public class HomeViewModel
{
    public CreateRoomViewModel Create { get; set; } = new();
    public JoinRoomViewModel Join { get; set; } = new();
}

public class RoomCreatedViewModel
{
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public string InviteUrl { get; set; } = string.Empty;
    public bool IsPrivate { get; set; }
}

public class BoardViewModel
{
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public RoomRole Role { get; set; }
    /// <summary>Short-lived credential the agent presents to the TCP server. Never logged.</summary>
    public string Ticket { get; set; } = string.Empty;
    public string InviteUrl { get; set; } = string.Empty;
    public int DefaultAgentPort { get; set; }
}
