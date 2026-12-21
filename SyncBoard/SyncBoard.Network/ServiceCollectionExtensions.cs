using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SyncBoard.Core.Interfaces;
using SyncBoard.Core.Options;
using SyncBoard.Network.Connections;
using SyncBoard.Network.Persistence;
using SyncBoard.Network.Rooms;
using SyncBoard.Network.Security;
using SyncBoard.Network.Storage;
using SyncBoard.Network.TCP;
using SyncBoard.Network.UDP;

namespace SyncBoard.Network;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the whole socket server. All of these are singletons because they hold shared runtime state
    /// (rooms, sessions, endpoints); they are thread-safe by design. Hosted services are registered so that they
    /// START in order (persistence, UDP, TCP) and STOP in reverse - the TCP server stops accepting first and the
    /// persistence worker flushes last, so no committed operation is lost on shutdown.
    /// </summary>
    public static IServiceCollection AddSyncBoardNetwork(this IServiceCollection services, IConfiguration configuration, bool useInMemoryStorage = false)
    {
        services.Configure<NetworkOptions>(configuration.GetSection(NetworkOptions.SectionName));
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<NetworkOptions>>().Value);

        if (useInMemoryStorage)
        {
            services.AddSingleton<IRoomStore, InMemoryRoomStore>();
            services.AddSingleton<IBoardStore, InMemoryBoardStore>();
        }

        services.AddSingleton<ServerEndpointInfo>();
        services.AddSingleton<ConnectionManager>();
        services.AddSingleton<TcpConnectionManager>();
        services.AddSingleton<UdpClientManager>();
        services.AddSingleton<UdpOutbox>();
        services.AddSingleton<TicketStore>();
        services.AddSingleton<PersistenceQueue>();
        services.AddSingleton<RoomManager>();
        services.AddSingleton<RoomService>();
        services.AddSingleton<TcpMessageHandler>();
        services.AddSingleton<UdpMessageHandler>();

        services.AddSingleton<PersistenceWorker>();
        services.AddSingleton<UdpServer>();
        services.AddSingleton<TcpServer>();
        services.AddHostedService(sp => sp.GetRequiredService<PersistenceWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<UdpServer>());
        services.AddHostedService(sp => sp.GetRequiredService<TcpServer>());
        return services;
    }
}
