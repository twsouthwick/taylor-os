using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class MailboxAccountConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<MailboxAccount>
{
    public void Configure(EntityTypeBuilder<MailboxAccount> entity)
    {
        entity.ToTable("mailbox_accounts");
        entity.HasKey(a => new { a.OwnerId, a.Alias });
        entity.HasQueryFilter(a => context.CurrentOwnerId == a.OwnerId);
        entity.Property(a => a.Alias).HasMaxLength(64);
        entity.Property(a => a.Provider).HasMaxLength(32).IsRequired();
        entity.Property(a => a.DisplayName).HasMaxLength(256);
        entity.Property<uint>("xmin").IsRowVersion();
        entity.HasOne<OwnerRecord>()
            .WithMany()
            .HasForeignKey(a => a.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);

        // Selection lives on the account row itself rather than a separate singleton
        // "current selection" table - a partial unique index enforces at most one
        // selection for each owner.
        entity.HasIndex(a => new { a.OwnerId, a.IsSelected })
            .IsUnique()
            .HasFilter("\"IsSelected\" = true");
    }
}

internal sealed class PreparedMailboxOperationConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<PreparedMailboxOperationRecord>
{
    public void Configure(EntityTypeBuilder<PreparedMailboxOperationRecord> entity)
    {
        entity.ToTable("prepared_mailbox_operations");
        entity.HasKey(o => new { o.OwnerId, o.OperationId });
        entity.HasQueryFilter(o => context.CurrentOwnerId == o.OwnerId);
        entity.Property(o => o.OperationId).HasMaxLength(64);
        entity.Property(o => o.Type).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(o => o.MailboxAlias).HasMaxLength(64).IsRequired();
        entity.Property(o => o.Folder).HasMaxLength(256).IsRequired();
        entity.Property(o => o.Summary).HasMaxLength(1024).IsRequired();
        entity.Property(o => o.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property<uint>("xmin").IsRowVersion();
        entity.HasIndex(o => new { o.OwnerId, o.ExpiresAtUtc });
        entity.HasIndex(o => o.ExpiresAtUtc);
        entity.HasOne<MailboxAccount>()
            .WithMany()
            .HasForeignKey(o => new { o.OwnerId, o.MailboxAlias })
            .HasConstraintName(TayOsDbContext.PreparedOperationAccountForeignKey)
            .OnDelete(DeleteBehavior.Cascade);

        // Message IDs are an opaque, order-preserving list with no relational value of their
        // own, so they are stored as a single JSON column rather than a child table.
        var messageIdsProperty = entity.Property(o => o.MessageIds)
            .HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>());
        messageIdsProperty.Metadata.SetValueComparer(new ValueComparer<List<string>>(
            (left, right) => (left ?? new List<string>()).SequenceEqual(right ?? new List<string>()),
            value => value.Aggregate(0, (hash, id) => HashCode.Combine(hash, id.GetHashCode())),
            value => value.ToList()));
    }
}

internal sealed class ConnectedAccountConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<ConnectedAccount>
{
    public void Configure(EntityTypeBuilder<ConnectedAccount> entity)
    {
        entity.ToTable("connected_accounts");
        entity.HasKey(a => new { a.OwnerId, a.Provider, a.ProviderAccountId });
        entity.HasQueryFilter(a => context.CurrentOwnerId == a.OwnerId);
        entity.Property(a => a.Provider).HasMaxLength(32);
        entity.Property(a => a.ProviderAccountId).HasMaxLength(255).UseCollation("C");
        entity.Property(a => a.ConnectionId).HasMaxLength(64);
        entity.Property(a => a.ProtectedTokens).IsRequired();
        entity.Property(a => a.ExcludedCalendarIds).HasColumnType("jsonb");
        entity.HasOne(a => a.Mailbox).WithOne()
            .HasForeignKey<ConnectedAccount>(a => new { a.OwnerId, a.ConnectionId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

// Deliberately not tied to the connection, so a disconnect's bump survives the connection's deletion.
internal sealed class ConnectionCacheGenerationConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<ConnectionCacheGeneration>
{
    public void Configure(EntityTypeBuilder<ConnectionCacheGeneration> entity)
    {
        entity.ToTable("connection_cache_generations");
        entity.HasKey(g => new { g.OwnerId, g.ConnectionId });
        entity.HasQueryFilter(g => context.CurrentOwnerId == g.OwnerId);
        entity.Property(g => g.ConnectionId).HasMaxLength(64);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(g => g.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
