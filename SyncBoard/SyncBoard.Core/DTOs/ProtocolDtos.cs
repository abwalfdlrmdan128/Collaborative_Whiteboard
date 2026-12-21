using System.Text.Json;
using SyncBoard.Core.Enums;

namespace SyncBoard.Core.DTOs;

public sealed record AuthRequest(string Ticket);

public sealed record MemberDto(string UserId, string DisplayName, RoomRole Role, bool Online);

public sealed record AuthOkPayload(
    string ConnectionId,
    string UserId,
    string DisplayName,
    RoomRole Role,
    string RoomCode,
    string RoomName,
    string UdpToken,
    int UdpPort,
    long LastSequence,
    IReadOnlyList<MemberDto> Members);

public sealed record AuthFailPayload(string Reason);

public sealed record BoardOpDto(long Sequence, string UserId, MessageType Type, string? MessageId, JsonElement Payload, bool Active);

public sealed record BoardStatePayload(int ChunkIndex, bool IsLast, long LastSequence, IReadOnlyList<BoardOpDto> Ops);

/// <summary>Payload of OperationAck: which operation type was committed + (for Undo/Redo/Clear) the server-resolved effect.</summary>
public sealed record OperationAckPayload(MessageType OperationType, JsonElement? Effect);

public sealed record OperationRejectedPayload(string? ClientMessageId, string Reason);

public sealed record UserJoinedPayload(MemberDto User);

public sealed record UserLeftPayload(string UserId, bool Removed);

public sealed record ErrorPayload(string Message);

// ---- HTTP API DTOs ----
public sealed record RoomInfoDto(string RoomCode, string Name, bool IsActive, bool IsPrivate, int MemberCount, int OnlineCount);

public sealed record CreateRoomRequest(string DisplayName, string? RoomName, string? Passcode);

public sealed record JoinRoomRequest(string DisplayName, string? Passcode);

public sealed record RoomSessionDto(string RoomCode, string RoomName, string UserId, string DisplayName, RoomRole Role, string Ticket, string InviteUrl);
