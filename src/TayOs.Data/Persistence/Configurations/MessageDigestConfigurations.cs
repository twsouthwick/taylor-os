using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class MessageDigestConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<MessageDigestRecord>
{
    public void Configure(EntityTypeBuilder<MessageDigestRecord> entity)
    {
        entity.ToTable("message_digests");
        entity.HasKey(d => d.OwnerId);
        entity.HasQueryFilter(d => context.CurrentOwnerId == d.OwnerId);
        entity.Property(d => d.Model).HasMaxLength(256);
        entity.Property(d => d.PromptVersion).HasMaxLength(32);
        entity.HasOne<OwnerRecord>().WithOne().HasForeignKey<MessageDigestRecord>(d => d.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MessageDigestThreadConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<MessageDigestThreadRecord>
{
    public void Configure(EntityTypeBuilder<MessageDigestThreadRecord> entity)
    {
        entity.ToTable("message_digest_threads");
        entity.HasKey(t => new { t.OwnerId, t.ThreadKey });
        entity.HasQueryFilter(t => context.CurrentOwnerId == t.OwnerId);
        entity.Property(t => t.ThreadKey).HasMaxLength(256).UseCollation("C");
        entity.Property(t => t.ConnectionAlias).HasMaxLength(64);
        entity.Property(t => t.ContentHash).HasMaxLength(64);
        entity.Property(t => t.Model).HasMaxLength(256);
        entity.Property(t => t.PromptVersion).HasMaxLength(32);
        entity.HasOne<MailboxAccount>().WithMany().HasForeignKey(t => new { t.OwnerId, t.ConnectionAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MessageActionItemConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<MessageActionItemRecord>
{
    public void Configure(EntityTypeBuilder<MessageActionItemRecord> entity)
    {
        entity.ToTable("message_action_items");
        entity.HasKey(i => new { i.OwnerId, i.ItemKey });
        entity.HasQueryFilter(i => context.CurrentOwnerId == i.OwnerId);
        entity.Property(i => i.ItemKey).HasMaxLength(64).UseCollation("C");
        entity.Property(i => i.ThreadKey).HasMaxLength(256).UseCollation("C");
        entity.Property(i => i.AskedOf).HasMaxLength(16);
        entity.HasOne<MessageDigestThreadRecord>().WithMany().HasForeignKey(i => new { i.OwnerId, i.ThreadKey })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MessageActionItemStateConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<MessageActionItemStateRecord>
{
    public void Configure(EntityTypeBuilder<MessageActionItemStateRecord> entity)
    {
        entity.ToTable("message_action_item_states");
        entity.HasKey(s => new { s.OwnerId, s.ItemKey });
        entity.HasQueryFilter(s => context.CurrentOwnerId == s.OwnerId);
        entity.Property(s => s.ItemKey).HasMaxLength(64).UseCollation("C");
        entity.Property(s => s.State).HasMaxLength(16);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(s => s.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
