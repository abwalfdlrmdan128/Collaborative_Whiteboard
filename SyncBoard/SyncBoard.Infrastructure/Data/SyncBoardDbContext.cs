using Microsoft.EntityFrameworkCore;
using SyncBoard.Core.Entities;

namespace SyncBoard.Infrastructure.Data;

public class SyncBoardDbContext : DbContext
{
    public SyncBoardDbContext(DbContextOptions<SyncBoardDbContext> options) : base(options) { }

    public DbSet<User> Users => Set<User>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<RoomMember> RoomMembers => Set<RoomMember>();
    public DbSet<DrawingOperation> DrawingOperations => Set<DrawingOperation>();
    public DbSet<BoardSnapshot> BoardSnapshots => Set<BoardSnapshot>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Picks up every IEntityTypeConfiguration<T> in the Configurations folder.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(SyncBoardDbContext).Assembly);
    }
}
