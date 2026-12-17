namespace TayOs.Data;

/// <summary>
/// Local, owner-scoped copy of one Inbox message. Provider text is untrusted data. Classification
/// and <see cref="HandledAtUtc"/> are Taylor OS state only and are never written to the provider.
/// </summary>
internal sealed class InboxMessageRecord
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string ProviderMessageId { get; set; } = null!;
    public string Sender { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Preview { get; set; }
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public bool IsRead { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? HandledAtUtc { get; set; }

    /// <summary>Changes whenever the classified content changes, so stale classifications are not saved.</summary>
    public int ContentVersion { get; set; }
    public MessageAttention? Attention { get; set; }
    public CleanupSuggestion? Suggestion { get; set; }
    public string? ClassificationRationale { get; set; }
    public DateTimeOffset? ClassifiedAtUtc { get; set; }
}

internal enum InboxSyncStatus { NeverSynced, Succeeded, Failed, Reconnect }

/// <summary>Per-mailbox sync cursor and freshness. A failed refresh never clears the last good snapshot.</summary>
internal sealed class InboxSyncState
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

/// <summary>What the user must do about a message. Values mirror the Taylor OS canvas.</summary>
public enum MessageAttention { None, Reply, TakeAction, Verify, Read }

/// <summary>A suggestion only. Applying cleanup is a separate, approval-based story.</summary>
public enum CleanupSuggestion { Keep, Archive, Delete }
