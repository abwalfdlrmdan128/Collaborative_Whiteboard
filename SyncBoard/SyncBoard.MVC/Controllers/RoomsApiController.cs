using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SyncBoard.Core.DTOs;
using SyncBoard.MVC.Services;
using SyncBoard.Network.Connections;
using SyncBoard.Network.Rooms;
using SyncBoard.Network.TCP;
using SyncBoard.Network.UDP;

namespace SyncBoard.MVC.Controllers;

/// <summary>
/// JSON API: create / validate / join rooms, list members, load the board, inspect live socket stats.
/// Read endpoints for a room's data require membership: either the session ticket in the X-SyncBoard-Ticket header
/// or the signed room cookie.
/// </summary>
[ApiController]
[Route("api/rooms")]
public class RoomsApiController : ControllerBase
{
    private readonly RoomService _rooms;
    private readonly RoomSessionCookie _cookie;
    private readonly TcpConnectionManager _tcpConnections;
    private readonly UdpServer _udpServer;
    private readonly UdpMessageHandler _udpHandler;
    private readonly RoomManager _roomManager;
    private readonly ServerEndpointInfo _endpoints;

    public RoomsApiController(RoomService rooms, RoomSessionCookie cookie,
        TcpConnectionManager tcpConnections, UdpServer udpServer, UdpMessageHandler udpHandler,
        RoomManager roomManager, ServerEndpointInfo endpoints)
    {
        _rooms = rooms;
        _cookie = cookie;
        _tcpConnections = tcpConnections;
        _udpServer = udpServer;
        _udpHandler = udpHandler;
        _roomManager = roomManager;
        _endpoints = endpoints;
    }

    /// <summary>Validate a room id: does it exist, is it active, is it private?</summary>
    [HttpGet("{code}")]
    public async Task<ActionResult<RoomInfoDto>> Get(string code, CancellationToken ct)
    {
        var info = await _rooms.GetRoomInfoAsync(code, ct);
        return info == null ? NotFound(new { error = "Room not found." }) : info;
    }

    [HttpPost, EnableRateLimiting("rooms")]
    public async Task<ActionResult<RoomSessionDto>> Create([FromBody] CreateRoomRequest request, CancellationToken ct)
    {
        var outcome = await _rooms.CreateRoomAsync(request.DisplayName, request.RoomName, request.Passcode, ct);
        if (!outcome.Succeeded) return BadRequest(new { error = RoomController.Describe(outcome.Error) });
        _cookie.Set(HttpContext, outcome.Session!.RoomCode, outcome.Session.UserId);
        return Created($"/api/rooms/{outcome.Session.RoomCode}", ToDto(outcome.Session));
    }

    [HttpPost("{code}/join"), EnableRateLimiting("rooms")]
    public async Task<ActionResult<RoomSessionDto>> Join(string code, [FromBody] JoinRoomRequest request, CancellationToken ct)
    {
        var outcome = await _rooms.JoinRoomAsync(code, request.DisplayName, request.Passcode, ct);
        if (!outcome.Succeeded)
        {
            var status = outcome.Error is RoomError.RoomNotFound or RoomError.RoomInactive ? 404 : 400;
            return StatusCode(status, new { error = RoomController.Describe(outcome.Error) });
        }
        _cookie.Set(HttpContext, outcome.Session!.RoomCode, outcome.Session.UserId);
        return ToDto(outcome.Session);
    }

    [HttpGet("{code}/members")]
    public async Task<ActionResult<IReadOnlyList<MemberDto>>> Members(string code, CancellationToken ct)
    {
        if (await Authorize(code, ct) == null) return Unauthorized();
        var runtime = await _rooms.GetRuntimeAsync(code, ct);
        return runtime == null ? NotFound() : Ok(runtime.GetMemberDtos());
    }

    [HttpGet("{code}/board")]
    public async Task<ActionResult<BoardStatePayload>> Board(string code, CancellationToken ct)
    {
        if (await Authorize(code, ct) == null) return Unauthorized();
        var runtime = await _rooms.GetRuntimeAsync(code, ct);
        return runtime == null ? NotFound() : runtime.GetBoardCopy();
    }

    [HttpGet("{code}/stats")]
    public async Task<ActionResult> Stats(string code, CancellationToken ct)
    {
        if (await Authorize(code, ct) == null) return Unauthorized();
        var runtime = await _rooms.GetRuntimeAsync(code, ct);
        if (runtime == null) return NotFound();

        return Ok(new
        {
            tcpPort = _endpoints.TcpPort,
            udpPort = _endpoints.UdpPort,
            activeRooms = _roomManager.RoomCount,
            tcpConnections = _tcpConnections.Count,
            roomSessions = runtime.SessionCount,
            roomOnlineUsers = runtime.OnlineUserCount,
            roomSequence = runtime.LastSequence,
            udpForwarded = _udpHandler.Forwarded,
            udpStaleDropped = _udpHandler.Stale,
            udpRateLimited = _udpHandler.RateLimited,
            udpUnregistered = _udpHandler.Unregistered,
            udpMalformed = _udpHandler.Malformed,
            udpOversizedDropped = _udpServer.OversizedDropped
        });
    }

    private Task<Guid?> Authorize(string code, CancellationToken ct)
    {
        var normalized = SyncBoard.Core.Security.RoomCode.Normalize(code);
        Request.Headers.TryGetValue("X-SyncBoard-Ticket", out var ticket);
        return _rooms.ResolveMemberAsync(normalized, ticket.ToString(), _cookie.Get(HttpContext, normalized), ct);
    }

    private RoomSessionDto ToDto(RoomSession s) => new(s.RoomCode, s.RoomName, s.UserId.ToString("N"), s.DisplayName, s.Role, s.Ticket,
        Url.Action("Join", "Room", new { id = s.RoomCode }, Request.Scheme)!);
}
