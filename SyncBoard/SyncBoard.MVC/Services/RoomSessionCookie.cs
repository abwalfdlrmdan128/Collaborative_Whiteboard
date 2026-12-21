using Microsoft.AspNetCore.DataProtection;

namespace SyncBoard.MVC.Services;

/// <summary>
/// Remembers "this browser is user X in room Y" in a tamper-proof (Data Protection encrypted + signed), HttpOnly,
/// SameSite=Strict cookie, one cookie per room so a person can sit in several rooms. JavaScript cannot read it.
/// On every board load the controller turns it into a fresh short-lived socket ticket.
/// </summary>
public sealed class RoomSessionCookie
{
    private readonly IDataProtector _protector;

    public RoomSessionCookie(IDataProtectionProvider provider) => _protector = provider.CreateProtector("SyncBoard.RoomSession.v1");

    private static string CookieName(string roomCode) => "sb_" + roomCode;

    public void Set(HttpContext http, string roomCode, Guid userId)
    {
        var value = _protector.Protect($"{userId:N}|{roomCode}");
        http.Response.Cookies.Append(CookieName(roomCode), value, new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Expires = DateTimeOffset.UtcNow.AddHours(12),
            IsEssential = true
        });
    }

    public Guid? Get(HttpContext http, string roomCode)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName(roomCode), out var raw) || string.IsNullOrEmpty(raw)) return null;
        try
        {
            var parts = _protector.Unprotect(raw).Split('|');
            if (parts.Length == 2 && parts[1] == roomCode && Guid.TryParseExact(parts[0], "N", out var id)) return id;
        }
        catch (System.Security.Cryptography.CryptographicException) { /* tampered or from another key ring */ }
        return null;
    }

    public void Delete(HttpContext http, string roomCode) => http.Response.Cookies.Delete(CookieName(roomCode));
}
