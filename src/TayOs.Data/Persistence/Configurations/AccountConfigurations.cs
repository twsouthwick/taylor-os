using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class AccountConnectionConfiguration : IEntityTypeConfiguration<AccountConnection>
{
    public void Configure(EntityTypeBuilder<AccountConnection> entity)
    {
        entity.ToTable(PlatformTables.AccountConnections);
        entity.HasKey(a => new { a.OwnerId, a.Alias });
        entity.Property(a => a.Alias).HasMaxLength(64);
        entity.Property(a => a.Provider).HasMaxLength(32).IsRequired();
        entity.Property(a => a.DisplayName).HasMaxLength(256);
        entity.WithRowVersion();
        entity.HasOne<OwnerRecord>()
            .WithMany()
            .HasForeignKey(a => a.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

// Deliberately not tied to the connection, so a disconnect's bump survives the connection's deletion.
internal sealed class ConnectionCacheGenerationConfiguration : IEntityTypeConfiguration<ConnectionCacheGeneration>
{
    public void Configure(EntityTypeBuilder<ConnectionCacheGeneration> entity)
    {
        entity.ToTable("connection_cache_generations");
        entity.HasKey(g => new { g.OwnerId, g.ConnectionId });
        entity.Property(g => g.ConnectionId).HasMaxLength(64);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(g => g.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
