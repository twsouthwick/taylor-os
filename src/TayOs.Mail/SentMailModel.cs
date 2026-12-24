using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Mail;

/// <summary>
/// The Sent folder's sync cursor and freshness for one mailbox. Sent mail is kept only to complete conversation threads: it
/// never joins the Inbox copy that triage and cleanup read. Removing the row removes the saved Sent messages.
/// </summary>
internal sealed class SentMailStateRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;

    /// <summary>The provider's Sent folder ID the cursor belongs to. A different ID starts from a new snapshot.</summary>
    public string FolderId { get; set; } = null!;

    /// <summary>The protected provider cursor; null until the first snapshot completes.</summary>
    public string? Cursor { get; set; }
    public InboxSyncStatus Status { get; set; }
    public DateTimeOffset? LastAttemptAtUtc { get; set; }
    public DateTimeOffset? LastSuccessAtUtc { get; set; }
    public string? LastError { get; set; }
    public int CursorResets { get; set; }
}

/// <summary>
/// Local, owner-scoped copy of one sent message's thread facts and protected preview. One row per message, whatever labels it
/// carries. Provider text is untrusted data.
/// </summary>
internal sealed class SentMailMessageRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string ProviderMessageId { get; set; } = null!;
    public string Sender { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Preview { get; set; }
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public string? ConversationId { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

internal sealed class SentMailStateConfiguration : IEntityTypeConfiguration<SentMailStateRecord>
{
    public void Configure(EntityTypeBuilder<SentMailStateRecord> entity)
    {
        entity.ToTable("sent_sync_states");
        entity.HasKey(s => new { s.OwnerId, s.MailboxAlias });
        entity.Property(s => s.MailboxAlias).HasMaxLength(64);
        entity.Property(s => s.FolderId).HasMaxLength(512).AsOrdinal();
        entity.Property(s => s.Status).HasConversion<string>().HasMaxLength(32);
        entity.Property(s => s.LastError).HasMaxLength(256);
        entity.WithRowVersion();
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(s => new { s.OwnerId, s.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class SentMailMessageConfiguration : IEntityTypeConfiguration<SentMailMessageRecord>
{
    public void Configure(EntityTypeBuilder<SentMailMessageRecord> entity)
    {
        entity.ToTable("sent_messages");
        entity.HasKey(m => new { m.OwnerId, m.MailboxAlias, m.ProviderMessageId });
        entity.Property(m => m.MailboxAlias).HasMaxLength(64);
        entity.Property(m => m.ProviderMessageId).HasMaxLength(512).AsOrdinal();
        entity.Property(m => m.Sender).HasMaxLength(256);
        entity.Property(m => m.Subject).HasMaxLength(512);
        entity.Property(m => m.ConversationId).HasMaxLength(512).AsOrdinal();
        entity.HasIndex(m => new { m.OwnerId, m.MailboxAlias, m.ConversationId });
        entity.HasIndex(m => new { m.OwnerId, m.ReceivedAtUtc });
        entity.HasOne<SentMailStateRecord>().WithMany().HasForeignKey(m => new { m.OwnerId, m.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}
