using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace TayOs.Data;

/// <summary>
/// EF Core backing store for the whole taylor-os app - not just mailbox data. The database
/// itself is provisioned by <c>TayOs.AppHost</c> as a single Postgres resource named "taylordb";
/// this context never hardcodes a connection string, it is supplied via configuration (populated
/// by Aspire's <c>WithReference(...)</c>). Mailbox-related entities live here today; future
/// domains should add their own <c>DbSet</c>s and a dedicated <c>Configure*</c> method below
/// rather than creating a separate <see cref="DbContext"/>/database.
/// </summary>
public sealed class TayOsDbContext : DbContext
{
    public TayOsDbContext(DbContextOptions<TayOsDbContext> options)
        : base(options)
    {
    }

    public DbSet<MailboxAccount> MailboxAccounts => Set<MailboxAccount>();

    public DbSet<PreparedMailboxOperationRecord> PreparedMailboxOperations => Set<PreparedMailboxOperationRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureMailbox(modelBuilder);
    }

    private static void ConfigureMailbox(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MailboxAccount>(entity =>
        {
            entity.ToTable("mailbox_accounts");
            entity.HasKey(a => a.Alias);
            entity.Property(a => a.Alias).HasMaxLength(64);
            entity.Property(a => a.Provider).HasMaxLength(32).IsRequired();
            entity.Property(a => a.DisplayName).HasMaxLength(256);

            // Selection lives on the account row itself rather than a separate singleton
            // "current selection" table - a partial unique index enforces that at most one
            // account is ever selected at a time.
            entity.HasIndex(a => a.IsSelected)
                .IsUnique()
                .HasFilter("\"IsSelected\" = true");
        });

        modelBuilder.Entity<PreparedMailboxOperationRecord>(entity =>
        {
            entity.ToTable("prepared_mailbox_operations");
            entity.HasKey(o => o.OperationId);
            entity.Property(o => o.OperationId).HasMaxLength(64);
            entity.Property(o => o.Type).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(o => o.MailboxAlias).HasMaxLength(64).IsRequired();
            entity.Property(o => o.Folder).HasMaxLength(256).IsRequired();
            entity.Property(o => o.Summary).HasMaxLength(1024).IsRequired();
            entity.Property(o => o.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.HasIndex(o => o.ExpiresAtUtc);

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
        });
    }
}
