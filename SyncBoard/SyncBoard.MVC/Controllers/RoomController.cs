using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SyncBoard.Core.Security;
using SyncBoard.MVC.Services;
using SyncBoard.MVC.ViewModels;
using SyncBoard.Network.Rooms;

namespace SyncBoard.MVC.Controllers;

/// <summary>
/// Thin controller: validates input, calls <see cref="RoomService"/> (all business logic lives there), keeps the signed
/// room cookie and renders views. It contains no networking code.
/// </summary>
public class RoomController : Controller
{
    private readonly RoomService _rooms;
    private readonly RoomSessionCookie _cookie;
    private readonly IConfiguration _config;

    public RoomController(RoomService rooms, RoomSessionCookie cookie, IConfiguration config)
    {
        _rooms = rooms;
        _cookie = cookie;
        _config = config;
    }

    // ----------------------------------------------------------------- create

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("rooms")]
    public async Task<IActionResult> Create([Bind(Prefix = "Create")] CreateRoomViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View("~/Views/Home/Index.cshtml", new HomeViewModel { Create = model });

        var outcome = await _rooms.CreateRoomAsync(model.DisplayName, model.RoomName, model.Passcode, ct);
        if (!outcome.Succeeded)
        {
            ModelState.AddModelError("Create." + (outcome.Error == RoomError.InvalidPasscode ? nameof(model.Passcode) : nameof(model.DisplayName)), Describe(outcome.Error));
            return View("~/Views/Home/Index.cshtml", new HomeViewModel { Create = model });
        }

        _cookie.Set(HttpContext, outcome.Session!.RoomCode, outcome.Session.UserId);
        return RedirectToAction(nameof(Created), new { id = outcome.Session.RoomCode });
    }

    [HttpGet]
    public async Task<IActionResult> Created(string id, CancellationToken ct)
    {
        var code = RoomCode.Normalize(id);
        var userId = await _rooms.ResolveMemberAsync(code, null, _cookie.Get(HttpContext, code), ct);
        if (userId == null) return RedirectToAction(nameof(Join), new { id = code });

        var info = await _rooms.GetRoomInfoAsync(code, ct);
        if (info == null) return RedirectToAction("Index", "Home");
        return View(new RoomCreatedViewModel { RoomCode = code, RoomName = info.Name, IsPrivate = info.IsPrivate, InviteUrl = InviteUrl(code) });
    }

    // ----------------------------------------------------------------- join

    [HttpGet]
    public async Task<IActionResult> Join(string? id, CancellationToken ct)
    {
        var code = RoomCode.Normalize(id);
        var model = new JoinRoomViewModel { RoomCode = code };

        if (RoomCode.IsValid(code))
        {
            // already a member from this browser? go straight to the board
            if (await _rooms.ResolveMemberAsync(code, null, _cookie.Get(HttpContext, code), ct) != null)
                return RedirectToAction(nameof(Board), new { id = code });

            var info = await _rooms.GetRoomInfoAsync(code, ct);
            if (info == null) ModelState.AddModelError(nameof(model.RoomCode), Describe(RoomError.RoomNotFound));
            else { model.RoomName = info.Name; model.RoomIsPrivate = info.IsPrivate; }
        }
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("rooms")]
    public async Task<IActionResult> Join([Bind(Prefix = "Join")] JoinRoomViewModel model, bool fromHome = false, CancellationToken ct = default)
    {
        if (!ModelState.IsValid)
            return fromHome ? View("~/Views/Home/Index.cshtml", new HomeViewModel { Join = model }) : View(model);

        var outcome = await _rooms.JoinRoomAsync(model.RoomCode, model.DisplayName, model.Passcode, ct);
        if (!outcome.Succeeded)
        {
            string field = outcome.Error switch
            {
                RoomError.InvalidName => nameof(model.DisplayName),
                RoomError.PasscodeRequired or RoomError.WrongPasscode => nameof(model.Passcode),
                _ => nameof(model.RoomCode)
            };
            ModelState.AddModelError("Join." + field, Describe(outcome.Error));
            if (outcome.Error is RoomError.PasscodeRequired or RoomError.WrongPasscode) model.RoomIsPrivate = true;
            return fromHome ? View("~/Views/Home/Index.cshtml", new HomeViewModel { Join = model }) : View(model);
        }

        _cookie.Set(HttpContext, outcome.Session!.RoomCode, outcome.Session.UserId);
        return RedirectToAction(nameof(Board), new { id = outcome.Session.RoomCode });
    }

    // ----------------------------------------------------------------- board

    [HttpGet]
    public async Task<IActionResult> Board(string id, CancellationToken ct)
    {
        var code = RoomCode.Normalize(id);
        var userId = _cookie.Get(HttpContext, code);
        if (userId == null) return RedirectToAction(nameof(Join), new { id = code });

        var outcome = await _rooms.RejoinAsync(userId.Value, code, ct);
        if (!outcome.Succeeded)
        {
            _cookie.Delete(HttpContext, code);       // stale cookie (room gone / user removed)
            return RedirectToAction(nameof(Join), new { id = code });
        }

        var s = outcome.Session!;
        Response.Headers.CacheControl = "no-store";   // the page embeds a ticket: never cache it
        return View(new BoardViewModel
        {
            RoomCode = s.RoomCode,
            RoomName = s.RoomName,
            UserId = s.UserId.ToString("N"),
            DisplayName = s.DisplayName,
            Role = s.Role,
            Ticket = s.Ticket,
            InviteUrl = InviteUrl(s.RoomCode),
            DefaultAgentPort = _config.GetValue("SyncBoard:Agent:DefaultPort", 17001)
        });
    }

    // ----------------------------------------------------------------- leave

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Leave(string id, CancellationToken ct)
    {
        var code = RoomCode.Normalize(id);
        var userId = _cookie.Get(HttpContext, code);
        if (userId != null) await _rooms.LeaveAsync(userId.Value, code, ct);
        _cookie.Delete(HttpContext, code);
        return RedirectToAction("Index", "Home");
    }

    // ----------------------------------------------------------------- helpers

    private string InviteUrl(string code) => Url.Action(nameof(Join), "Room", new { id = code }, Request.Scheme)!;

    internal static string Describe(RoomError e) => e switch
    {
        RoomError.InvalidName => "Use 1-24 letters, numbers, spaces, dots, dashes or underscores.",
        RoomError.InvalidPasscode => "Passcode must be 4-64 characters.",
        RoomError.InvalidRoomCode => "That doesn't look like a room ID (example: SB-A82K93).",
        RoomError.RoomNotFound => "No room with that ID exists.",
        RoomError.RoomInactive => "This room has been closed.",
        RoomError.PasscodeRequired => "This room is private. Enter its passcode.",
        RoomError.WrongPasscode => "Wrong passcode.",
        RoomError.RoomFull => "This room is full.",
        RoomError.NotAMember => "You are not a member of this room.",
        _ => "Something went wrong."
    };
}
