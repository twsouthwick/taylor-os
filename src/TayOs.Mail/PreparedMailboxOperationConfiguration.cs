using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Mail;

internal sealed class PreparedMailboxOperationConfiguration : IEntityTypeConfiguration<PreparedMailboxOperationRecord>
{
    internal const string AccountForeignKey = "FK_prepared_mailbox_operations_account_connections";

    public void Configure(EntityTypeBuilder<PreparedMailboxOperationRecord> entity)
    {
        entity.ToTable("prepared_mailbox_operations");
        entity.HasKey(o => new { o.OwnerId, o.OperationId });
        entity.Property(o => o.OperationId).HasMaxLength(64);
        entity.Property(o => o.Type).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(o => o.MailboxAlias).HasMaxLength(64).IsRequired();
        entity.Property(o => o.Folder).HasMaxLength(256).IsRequired();
        entity.Property(o => o.Summary).HasMaxLength(1024).IsRequired();
        entity.Property(o => o.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property<uint>("xmin").IsRowVersion();
        entity.HasIndex(o => new { o.OwnerId, o.ExpiresAtUtc });
        entity.HasIndex(o => o.ExpiresAtUtc);
        entity.HasOne<AccountConnection>()
            .WithMany()
            .HasForeignKey(o => new { o.OwnerId, o.MailboxAlias })
            .HasConstraintName(PreparedMailboxOperationConfiguration.AccountForeignKey)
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
