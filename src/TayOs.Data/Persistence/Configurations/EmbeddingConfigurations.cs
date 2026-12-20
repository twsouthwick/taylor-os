using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class MessageEmbeddingConfiguration : IEntityTypeConfiguration<MessageEmbedding>
{
    public void Configure(EntityTypeBuilder<MessageEmbedding> entity)
    {
        entity.ToTable("message_embeddings");
        entity.HasKey(e => new { e.OwnerId, e.MailboxAlias, e.ProviderMessageId });
        entity.Property(e => e.MailboxAlias).HasMaxLength(64);
        entity.Property(e => e.ProviderMessageId).HasMaxLength(512).UseCollation("C");
        entity.Property(e => e.Model).HasMaxLength(256).IsRequired();
        entity.Property(e => e.Vector).HasColumnType("vector");
        entity.HasOne<InboxMessageRecord>().WithOne()
            .HasForeignKey<MessageEmbedding>(e => new { e.OwnerId, e.MailboxAlias, e.ProviderMessageId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class InboxKeepVectorConfiguration : IEntityTypeConfiguration<InboxKeepVector>
{
    public void Configure(EntityTypeBuilder<InboxKeepVector> entity)
    {
        entity.ToTable("inbox_keep_vectors");
        entity.HasKey(k => new { k.OwnerId, k.MailboxAlias, k.SenderKey, k.ProviderMessageId });
        entity.Property(k => k.MailboxAlias).HasMaxLength(64);
        entity.Property(k => k.SenderKey).HasMaxLength(256).UseCollation("C");
        entity.Property(k => k.ProviderMessageId).HasMaxLength(512).UseCollation("C");
        entity.Property(k => k.Model).HasMaxLength(256).IsRequired();
        entity.Property(k => k.Vector).HasColumnType("vector");
        entity.HasOne<InboxSenderPreference>().WithMany()
            .HasForeignKey(k => new { k.OwnerId, k.MailboxAlias, k.SenderKey })
            .OnDelete(DeleteBehavior.Cascade);
    }
}
