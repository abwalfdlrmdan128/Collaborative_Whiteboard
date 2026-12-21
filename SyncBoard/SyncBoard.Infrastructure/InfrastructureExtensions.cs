using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SyncBoard.Core.Interfaces;
using SyncBoard.Infrastructure.Data;
using SyncBoard.Infrastructure.Repositories;

namespace SyncBoard.Infrastructure;

public static class InfrastructureExtensions
{
    public static IServiceCollection AddSyncBoardInfrastructure(this IServiceCollection services, string connectionString)
    {
        services.AddDbContextFactory<SyncBoardDbContext>(options =>
            options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure()));
        services.AddSingleton<IRoomStore, RoomStore>();
        services.AddSingleton<IBoardStore, BoardStore>();
        return services;
    }

    /// <summary>
    /// Applies EF Core migrations when the project has any (dotnet ef migrations add InitialCreate);
    /// otherwise creates the schema directly so a fresh clone runs without extra steps.
    /// </summary>
    public static async Task InitializeSyncBoardDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        var factory = services.GetRequiredService<IDbContextFactory<SyncBoardDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        if (db.Database.GetMigrations().Any())
            await db.Database.MigrateAsync(ct);
        else
            await db.Database.EnsureCreatedAsync(ct);
    }
}
