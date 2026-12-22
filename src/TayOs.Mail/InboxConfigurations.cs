using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Mail;

internal sealed class InboxTriageStateConfiguration : IEntityTypeConfiguration<InboxTriageState>
{
    public void Configure(EntityTypeBuilder<InboxTriageState> entity)
    {
        entity.ToTable("inbox_triage_states");
        entity.HasKey(s => new { s.OwnerId, s.MailboxAlias });
        entity.Property(s => s.MailboxAlias).HasMaxLength(64);
        entity.Property(s => s.AfterThread).HasMaxLength(514);
        entity.Property(s => s.SweepError).HasMaxLength(256);
        entity.Property(s => s.LastError).HasMaxLength(256);
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(s => new { s.OwnerId, s.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class InboxSyncStateConfiguration : IEntityTypeConfiguration<InboxSyncState>
{
    public void Configure(EntityTypeBuilder<InboxSyncState> entity)
    {
        entity.ToTable("inbox_sync_states");
        entity.HasKey(s => new { s.OwnerId, s.MailboxAlias });
        entity.Property(s => s.MailboxAlias).HasMaxLength(64);
        entity.Property(s => s.Status).HasConversion<string>().HasMaxLength(32);
        entity.Property(s => s.LastError).HasMaxLength(256);
        entity.Property<uint>("xmin").IsRowVersion();
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(s => new { s.OwnerId, s.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessageRecord>
{
    internal const string VisibleMembership = "VisibleMailMembership";

    public void Configure(EntityTypeBuilder<InboxMessageRecord> entity)
    {
        entity.ToTable("inbox_messages");
        entity.HasKey(m => new { m.OwnerId, m.MailboxAlias, m.ProviderMessageId });
        entity.Property(m => m.MailboxAlias).HasMaxLength(64);
        entity.Property(m => m.ProviderMessageId).HasMaxLength(512).UseCollation("C");
        entity.Property(m => m.FolderId).HasMaxLength(512).UseCollation("C");
        entity.Property(m => m.FolderName).HasMaxLength(256);
        entity.HasQueryFilter(VisibleMembership, m => !m.PendingFolderHandoff);
        entity.Property(m => m.Sender).HasMaxLength(256);
        entity.Property(m => m.SenderKey).HasMaxLength(256).UseCollation("C");
        entity.Property(m => m.Subject).HasMaxLength(512);
        entity.Property(m => m.ConversationId).HasMaxLength(512).UseCollation("C");
        entity.Property(m => m.Attention).HasConversion<string>().HasMaxLength(32);
        entity.Property(m => m.Suggestion).HasConversion<string>().HasMaxLength(32);
        entity.HasIndex(m => new { m.OwnerId, m.ReceivedAtUtc });
        entity.HasIndex(m => new { m.OwnerId, m.MailboxAlias, m.ConversationId });
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(m => new { m.OwnerId, m.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class InboxSenderPreferenceConfiguration : IEntityTypeConfiguration<InboxSenderPreference>
{
    public void Configure(EntityTypeBuilder<InboxSenderPreference> entity)
    {
        entity.ToTable("inbox_sender_preferences");
        entity.HasKey(p => new { p.OwnerId, p.MailboxAlias, p.SenderKey });
        entity.Property(p => p.MailboxAlias).HasMaxLength(64);
        entity.Property(p => p.SenderKey).HasMaxLength(256).UseCollation("C");
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(p => new { p.OwnerId, p.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}
