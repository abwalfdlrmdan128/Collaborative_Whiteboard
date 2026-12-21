using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using SyncBoard.Infrastructure;
using SyncBoard.MVC.Services;
using SyncBoard.Network;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews();
builder.Services.AddDataProtection();
builder.Services.AddSingleton<RoomSessionCookie>();

// ---- storage: SQL Server (EF Core) or in-memory for a quick demo without a database ----
bool inMemory = string.Equals(builder.Configuration["SyncBoard:Storage:Provider"], "InMemory", StringComparison.OrdinalIgnoreCase);
if (!inMemory)
{
    var cs = builder.Configuration.GetConnectionString("SyncBoard")
             ?? throw new InvalidOperationException("ConnectionStrings:SyncBoard is missing.");
    builder.Services.AddSyncBoardInfrastructure(cs);
}

// ---- the TCP + UDP socket server, hosted inside this process as BackgroundServices ----
builder.Services.AddSyncBoardNetwork(builder.Configuration, useInMemoryStorage: inMemory);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));   // time to flush the DB queue

// ---- throttle room creation / joining (passcode guessing, room-code scanning) ----
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("rooms", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

if (!inMemory) await app.Services.InitializeSyncBoardDatabaseAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    // No inline scripts anywhere. The page may open a WebSocket ONLY to the local agent on loopback.
    headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
        "connect-src 'self' ws://127.0.0.1:*; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    await next();
});

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthorization();

app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
