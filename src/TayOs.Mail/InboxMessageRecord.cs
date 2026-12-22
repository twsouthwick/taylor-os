
namespace TayOs.Mail;

/// <summary>
/// One owner-scoped message across the Inbox and watched folders. Provider text is untrusted data. Classification
/// and <see cref="HandledAtUtc"/> are Taylor OS state only and are never written to the provider.
/// </summary>
internal sealed class InboxMessageRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string ProviderMessageId { get; set; } = null!;
    // The Inbox takes precedence over watched folders when a message has multiple labels.
    public string? FolderId { get; set; }
    public string? FolderName { get; set; }
    // Hidden while sync looks for a destination, so a removal-first handoff doesn't discard the owner's state.
    public bool PendingFolderHandoff { get; set; }
    public string Sender { get; set; } = "";

    /// <summary>The sender's lowercased address, which keep rules and cleanup groups match on.</summary>
    public string SenderKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Preview { get; set; }
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public bool IsRead { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? HandledAtUtc { get; set; }

    /// <summary>The provider's thread id (Graph conversationId, Gmail threadId); null until a sync supplies one.</summary>
    public string? ConversationId { get; set; }

    /// <summary>Changes whenever the classified content changes, so stale classifications are not saved.</summary>
    public int ContentVersion { get; set; }
    public string? Triage { get; set; }
    public bool TriageStale { get; set; }
    public Guid? TriageNeedsYouGrant { get; set; }
    public MailCategory? Attention { get; set; }
    public MailSuggestion? Suggestion { get; set; }
    public string? ClassificationRationale { get; set; }
    public DateTimeOffset? ClassifiedAtUtc { get; set; }
}

/// <summary>Per-mailbox sync cursor and freshness. A failed refresh never clears the last good snapshot.</summary>
internal sealed class InboxSyncState : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string? Cursor { get; set; }
    public InboxSyncStatus Status { get; set; }
    public DateTimeOffset? LastAttemptAtUtc { get; set; }
    public DateTimeOffset? LastSuccessAtUtc { get; set; }
    public string? LastError { get; set; }
    public int CursorResets { get; set; }
}
