using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SyncBoard.Core.DTOs;
using SyncBoard.Core.Entities;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Interfaces;
using SyncBoard.Core.Options;
using SyncBoard.Core.Security;
using SyncBoard.Network.Security;
using Microsoft.Extensions.Options;

namespace SyncBoard.Network.Rooms;

public enum RoomError
{
    None, InvalidName, InvalidPasscode, InvalidRoomCode, RoomNotFound, RoomInactive,
    PasscodeRequired, WrongPasscode, RoomFull, NotAMember
}

/// <summary>What the HTTP layer needs after a successful create/join/rejoin.</summary>
public sealed record RoomSession(string RoomCode, string RoomName, Guid UserId, string DisplayName, RoomRole Role, string Ticket);

public sealed record RoomOutcome(RoomSession? Session, RoomError Error)
{
    public bool Succeeded => Session != null;
    public static RoomOutcome Ok(RoomSession s) => new(s, RoomError.None);
    public static RoomOutcome Fail(RoomError e) => new(null, e);
}

/// <summary>
/// Business logic for creating / joining / leaving rooms. Controllers call this and nothing else - there is no
/// networking or business logic in the MVC layer.
/// </summary>
public sealed partial class RoomService
{
    private readonly IRoomStore _store;
    private readonly RoomManager _rooms;
    private readonly TicketStore _tickets;
    private readonly NetworkOptions _options;
    private readonly ILogger<RoomService> _log;

    public RoomService(IRoomStore store, RoomManager rooms, TicketStore tickets, IOptions<NetworkOptions> options, ILogger<RoomService> log)
    {
        _store = store;
        _rooms = rooms;
        _tickets = tickets;
        _options = options.Value;
        _log = log;
    }

    [GeneratedRegex(@"^[\p{L}\p{N} _.\-]{1,24}$")] private static partial Regex NamePattern();

    public static string? NormalizeName(string? name)
    {
        var n = (name ?? string.Empty).Trim();
        return NamePattern().IsMatch(n) ? n : null;
    }

    public async Task<RoomOutcome> CreateRoomAsync(string? displayName, string? roomName, string? passcode, CancellationToken ct = default)
    {
        var name = NormalizeName(displayName);
        if (name == null) return RoomOutcome.Fail(RoomError.InvalidName);

        var title = string.IsNullOrWhiteSpace(roomName) ? $"{name}'s board" : roomName.Trim();
        if (title.Length > 60) return RoomOutcome.Fail(RoomError.InvalidName);

        bool isPrivate = !string.IsNullOrEmpty(passcode);
        if (isPrivate && (passcode!.Length < 4 || passcode.Length > 64)) return RoomOutcome.Fail(RoomError.InvalidPasscode);

        var user = await _store.CreateUserAsync(name, ct);

        Room? room = null;
        for (int attempt = 0; attempt < 10 && room == null; attempt++)
            room = await _store.CreateRoomAsync(RoomCode.Generate(), title, user.Id, isPrivate, isPrivate ? SecretHasher.Hash(passcode!) : null, ct);
        if (room == null) throw new InvalidOperationException("Could not generate a unique room code.");

        var runtime = _rooms.Register(room, new[] { new MemberInfo(user.Id, name, RoomRole.Owner) });
        var ticket = _tickets.Issue(user.Id, name, room.RoomCode, RoomRole.Owner);
        _log.LogInformation("Room {Room} created", room.RoomCode);
        return RoomOutcome.Ok(new RoomSession(runtime.Code, runtime.Name, user.Id, name, RoomRole.Owner, ticket));
    }

    public async Task<RoomOutcome> JoinRoomAsync(string? roomCode, string? displayName, string? passcode, CancellationToken ct = default)
    {
        var code = RoomCode.Normalize(roomCode);
        if (!RoomCode.IsValid(code)) return RoomOutcome.Fail(RoomError.InvalidRoomCode);
        var name = NormalizeName(displayName);
        if (name == null) return RoomOutcome.Fail(RoomError.InvalidName);

        var room = await _store.FindRoomByCodeAsync(code, ct);
        if (room == null) return RoomOutcome.Fail(RoomError.RoomNotFound);
        if (!room.IsActive) return RoomOutcome.Fail(RoomError.RoomInactive);

        if (room.IsPrivate)
        {
            if (string.IsNullOrEmpty(passcode)) return RoomOutcome.Fail(RoomError.PasscodeRequired);
            if (room.PasscodeHash == null || !SecretHasher.Verify(passcode, room.PasscodeHash)) return RoomOutcome.Fail(RoomError.WrongPasscode);
        }

        var runtime = await _rooms.GetOrLoadAsync(code, ct);
        if (runtime == null) return RoomOutcome.Fail(RoomError.RoomNotFound);
        if (runtime.Members.Count >= _options.MaxConnectionsPerRoom) return RoomOutcome.Fail(RoomError.RoomFull);

        var user = await _store.CreateUserAsync(name, ct);
        await _store.AddMemberAsync(room.Id, user.Id, RoomRole.Member, ct);
        runtime.AddMember(new MemberInfo(user.Id, name, RoomRole.Member));

        var ticket = _tickets.Issue(user.Id, name, code, RoomRole.Member);
        return RoomOutcome.Ok(new RoomSession(runtime.Code, runtime.Name, user.Id, name, RoomRole.Member, ticket));
    }

    /// <summary>Existing member (identified by the signed cookie) opens the board again: issue a fresh ticket.</summary>
    public async Task<RoomOutcome> RejoinAsync(Guid userId, string? roomCode, CancellationToken ct = default)
    {
        var code = RoomCode.Normalize(roomCode);
        if (!RoomCode.IsValid(code)) return RoomOutcome.Fail(RoomError.InvalidRoomCode);
        var runtime = await _rooms.GetOrLoadAsync(code, ct);
        if (runtime == null) return RoomOutcome.Fail(RoomError.RoomNotFound);
        if (!runtime.Members.TryGetValue(userId, out var member)) return RoomOutcome.Fail(RoomError.NotAMember);
        var ticket = _tickets.Issue(userId, member.DisplayName, code, member.Role);
        return RoomOutcome.Ok(new RoomSession(runtime.Code, runtime.Name, userId, member.DisplayName, member.Role, ticket));
    }

    public async Task LeaveAsync(Guid userId, string? roomCode, CancellationToken ct = default)
    {
        var code = RoomCode.Normalize(roomCode);
        _tickets.RevokeUser(userId, code);
        var room = await _store.FindRoomByCodeAsync(code, ct);
        if (room != null) await _store.RemoveMemberAsync(room.Id, userId, ct);
        if (_rooms.TryGet(code, out var runtime)) runtime.RemoveMember(userId);
    }

    public async Task<RoomInfoDto?> GetRoomInfoAsync(string? roomCode, CancellationToken ct = default)
    {
        var code = RoomCode.Normalize(roomCode);
        if (!RoomCode.IsValid(code)) return null;
        var room = await _store.FindRoomByCodeAsync(code, ct);
        if (room == null) return null;
        int members = 0, online = 0;
        if (_rooms.TryGet(code, out var rt)) { members = rt.Members.Count; online = rt.OnlineUserCount; }
        else members = (await _store.GetMembersAsync(room.Id, ct)).Count;
        return new RoomInfoDto(room.RoomCode, room.Name, room.IsActive, room.IsPrivate, members, online);
    }

    /// <summary>
    /// Who is calling? Accepts either a valid session ticket for that room, or a user id taken from the signed room cookie.
    /// Returns the user id only if that user is really a member of the room.
    /// </summary>
    public async Task<Guid?> ResolveMemberAsync(string? roomCode, string? ticket, Guid? cookieUserId, CancellationToken ct = default)
    {
        var code = RoomCode.Normalize(roomCode);
        if (!RoomCode.IsValid(code)) return null;
        Guid? candidate = null;
        if (!string.IsNullOrEmpty(ticket) && _tickets.TryGet(ticket, out var t) && t.RoomCode == code) candidate = t.UserId;
        else if (cookieUserId.HasValue) candidate = cookieUserId;
        if (candidate == null) return null;
        var runtime = await _rooms.GetOrLoadAsync(code, ct);
        return runtime != null && runtime.Members.ContainsKey(candidate.Value) ? candidate : null;
    }

    public Task<RoomRuntime?> GetRuntimeAsync(string? roomCode, CancellationToken ct = default)
        => _rooms.GetOrLoadAsync(RoomCode.Normalize(roomCode), ct);
}
