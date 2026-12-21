using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SyncBoard.Core.Entities;

namespace SyncBoard.Infrastructure.Configurations;

public class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("Users");
        b.HasKey(u => u.Id);
        b.Property(u => u.Id).ValueGeneratedNever();
        b.Property(u => u.DisplayName).IsRequired().HasMaxLength(24);
    }
}

public class RoomConfiguration : IEntityTypeConfiguration<Room>
{
    public void Configure(EntityTypeBuilder<Room> b)
    {
        b.ToTable("Rooms");
        b.HasKey(r => r.Id);
        b.Property(r => r.Id).ValueGeneratedNever();
        b.Property(r => r.RoomCode).IsRequired().HasMaxLength(16);
        b.Property(r => r.Name).IsRequired().HasMaxLength(60);
        b.Property(r => r.PasscodeHash).HasMaxLength(200);

        b.HasIndex(r => r.RoomCode).IsUnique();             // join lookups + uniqueness of the public code
        b.HasIndex(r => r.OwnerId);

        b.HasOne(r => r.Owner).WithMany().HasForeignKey(r => r.OwnerId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class RoomMemberConfiguration : IEntityTypeConfiguration<RoomMember>
{
    public void Configure(EntityTypeBuilder<RoomMember> b)
    {
        b.ToTable("RoomMembers");
        b.HasKey(m => m.Id);
        b.HasIndex(m => new { m.RoomId, m.UserId }).IsUnique();   // a user is a member of a room at most once

        b.HasOne(m => m.Room).WithMany(r => r.Members).HasForeignKey(m => m.RoomId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(m => m.User).WithMany(u => u.Memberships).HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class DrawingOperationConfiguration : IEntityTypeConfiguration<DrawingOperation>
{
    public void Configure(EntityTypeBuilder<DrawingOperation> b)
    {
        b.ToTable("DrawingOperations");
        b.HasKey(o => o.Id);
        b.Property(o => o.OperationType).IsRequired().HasMaxLength(32);
        b.Property(o => o.Payload).IsRequired();                 // nvarchar(max): raw JSON
        b.Property(o => o.ClientMessageId).HasMaxLength(64);

        // The room-level sequence number is unique per room: the database itself refuses a duplicated/skipped log entry.
        b.HasIndex(o => new { o.RoomId, o.SequenceNumber }).IsUnique();

        b.HasOne(o => o.Room).WithMany(r => r.Operations).HasForeignKey(o => o.RoomId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(o => o.User).WithMany().HasForeignKey(o => o.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class BoardSnapshotConfiguration : IEntityTypeConfiguration<BoardSnapshot>
{
    public void Configure(EntityTypeBuilder<BoardSnapshot> b)
    {
        b.ToTable("BoardSnapshots");
        b.HasKey(s => s.Id);
        b.Property(s => s.SnapshotData).IsRequired();
        b.HasIndex(s => new { s.RoomId, s.LastSequenceNumber });

        b.HasOne(s => s.Room).WithMany(r => r.Snapshots).HasForeignKey(s => s.RoomId).OnDelete(DeleteBehavior.Cascade);
    }
}
