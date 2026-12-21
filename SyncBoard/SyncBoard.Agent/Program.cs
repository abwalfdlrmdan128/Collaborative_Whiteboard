using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncBoard.Agent;
using SyncBoard.Agent.Bridge;

// Short command-line switches:  dotnet run -- --port 17002 --server 192.168.1.20 --tcp 9000 --udp 9001
var switchMappings = new Dictionary<string, string>
{
    ["--port"] = "Agent:LocalPort",
    ["--server"] = "Agent:ServerHost",
    ["--tcp"] = "Agent:TcpPort",
    ["--udp"] = "Agent:UdpPort",
    ["--origin"] = "Agent:AllowedOrigins:0",
    ["--pairing-code"] = "Agent:PairingCode"
};

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Configuration.AddCommandLine(args, switchMappings);
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<IOptions<AgentOptions>>();
    return new LocalWebSocketServer(options, PairingCode.GetOrCreate(options.Value), sp.GetRequiredService<ILoggerFactory>());
});
builder.Services.AddHostedService<AgentWorker>();

await builder.Build().RunAsync();

/// <summary>Runs the local WebSocket bridge until the process is stopped.</summary>
public sealed class AgentWorker : BackgroundService
{
    private readonly LocalWebSocketServer _server;
    private readonly AgentOptions _options;
    private readonly ILogger<AgentWorker> _log;

    public AgentWorker(LocalWebSocketServer server, IOptions<AgentOptions> options, ILogger<AgentWorker> log)
    {
        _server = server;
        _options = options.Value;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var code = PairingCode.GetOrCreate(_options);
        Console.WriteLine();
        Console.WriteLine("  ╔══════════════════════════════════════════════╗");
        Console.WriteLine("  ║            SyncBoard Local Agent             ║");
        Console.WriteLine("  ╠══════════════════════════════════════════════╣");
        Console.WriteLine($"  ║  Pairing code : {code,-29}║");
        Console.WriteLine($"  ║  Local bridge : ws://127.0.0.1:{_options.LocalPort,-14}║");
        Console.WriteLine($"  ║  Server       : {_options.ServerHost}:{_options.TcpPort} (TCP) / {_options.UdpPort} (UDP)".PadRight(49) + "║");
        Console.WriteLine("  ╚══════════════════════════════════════════════╝");
        Console.WriteLine("  Enter the pairing code in the whiteboard page when asked.");
        Console.WriteLine();

        try { await _server.RunAsync(stoppingToken); }
        catch (System.Net.HttpListenerException ex)
        {
            _log.LogCritical("Cannot start the local bridge on port {Port}: {Message}. Is another agent already running? Use --port to pick another port.",
                _options.LocalPort, ex.Message);
        }
    }
}
