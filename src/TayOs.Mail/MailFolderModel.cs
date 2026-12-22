using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Mail;

/// <summary>
/// A folder the owner chose to sync beyond the Inbox, with its own sync cursor and freshness. Removing the row removes the
/// folder's saved messages. Existing accounts have none, so they sync only the Inbox.
/// </summary>
internal sealed class WatchedMailFolderRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string FolderId { get; set; } = null!;
    public string DisplayName { get; set; } = "";
    public DateTimeOffset WatchedAtUtc { get; set; }

    /// <summary>
    /// Identifies this watch. A folder unwatched and watched again gets a new one, so a sync that read the earlier watch's
    /// cursor can't save into the new watch, which starts from a snapshot.
    /// </summary>
    public Guid WatchId { get; set; }

    /// <summary>The protected provider cursor; null until the first snapshot completes.</summary>
    public string? Cursor { get; set; }
    public InboxSyncStatus Status { get; set; }
    public DateTimeOffset? LastAttemptAtUtc { get; set; }
    public DateTimeOffset? LastSuccessAtUtc { get; set; }
    public string? LastError { get; set; }
    public int CursorResets { get; set; }
}

/// <summary>
/// Local, owner-scoped copy of one message in a watched folder. A message moved between watched folders keeps one row,
/// in its new folder; a Gmail message keeps one row per watched label it carries. Provider text is untrusted data.
/// </summary>
internal sealed class MailFolderMessageRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string FolderId { get; set; } = null!;
    public string ProviderMessageId { get; set; } = null!;
    public string Sender { get; set; } = "";
    public string SenderKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Preview { get; set; }
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public bool IsRead { get; set; }
    public string? ConversationId { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

internal sealed class WatchedMailFolderConfiguration : IEntityTypeConfiguration<WatchedMailFolderRecord>
{
    public void Configure(EntityTypeBuilder<WatchedMailFolderRecord> entity)
    {
        entity.ToTable("watched_folders");
        entity.HasKey(f => new { f.OwnerId, f.MailboxAlias, f.FolderId });
        entity.Property(f => f.MailboxAlias).HasMaxLength(64);
        entity.Property(f => f.FolderId).HasMaxLength(512).UseCollation("C");
        entity.Property(f => f.DisplayName).HasMaxLength(256);
        entity.Property(f => f.Status).HasConversion<string>().HasMaxLength(32);
        entity.Property(f => f.LastError).HasMaxLength(256);
        entity.Property<uint>("xmin").IsRowVersion();
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(f => new { f.OwnerId, f.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MailFolderMessageConfiguration : IEntityTypeConfiguration<MailFolderMessageRecord>
{
    public void Configure(EntityTypeBuilder<MailFolderMessageRecord> entity)
    {
        entity.ToTable("folder_messages");
        entity.HasKey(m => new { m.OwnerId, m.MailboxAlias, m.FolderId, m.ProviderMessageId });
        entity.Property(m => m.MailboxAlias).HasMaxLength(64);
        entity.Property(m => m.FolderId).HasMaxLength(512).UseCollation("C");
        entity.Property(m => m.ProviderMessageId).HasMaxLength(512).UseCollation("C");
        entity.Property(m => m.Sender).HasMaxLength(256);
        entity.Property(m => m.SenderKey).HasMaxLength(256).UseCollation("C");
        entity.Property(m => m.Subject).HasMaxLength(512);
        entity.Property(m => m.ConversationId).HasMaxLength(512).UseCollation("C");
        entity.HasIndex(m => new { m.OwnerId, m.MailboxAlias, m.ProviderMessageId });
        entity.HasIndex(m => new { m.OwnerId, m.MailboxAlias, m.FolderId, m.ReceivedAtUtc });
        // Unwatching a folder removes its messages with it.
        entity.HasOne<WatchedMailFolderRecord>().WithMany().HasForeignKey(m => new { m.OwnerId, m.MailboxAlias, m.FolderId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}
