using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace SyncBoard.Infrastructure.Data;

/// <summary>
/// Lets `dotnet ef migrations add ...` work against this project alone (no startup project needed).
/// Override the connection string with the SYNCBOARD_CONNECTION environment variable if needed.
/// </summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<SyncBoardDbContext>
{
    public SyncBoardDbContext CreateDbContext(string[] args)
    {
        var cs = "Data Source=DESKTOP-LJL0OJS;Initial Catalog=Board;Integrated Security=True;Encrypt=True;Trust Server Certificate=True";
        var options = new DbContextOptionsBuilder<SyncBoardDbContext>().UseSqlServer(cs).Options;
        return new SyncBoardDbContext(options);
    }
}
