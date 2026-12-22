
namespace TayOs.Mail;

internal enum CleanupItemOutcome { Attempting, Moved, Skipped, Failed }

/// <summary>
/// An owner's cleanup preview for one connection. It binds the grant revision, each exact message and content
/// version, and each destination. Only a confirmed plan can be applied, by the one ApplyCleanupPlan job that
/// confirmed it, and it never returns to <see cref="CleanupPlanStatus.Prepared"/>, so it can't be replayed.
/// </summary>
internal sealed class CleanupPlan : IOwnedEntity
{
    public Guid OwnerId { get; set; }

    /// <summary>The BuildCleanupPreview or AgenticCleanupTurn job that prepared this plan.</summary>
    public Guid Id { get; set; }
    public CleanupPlanSource Source { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string Provider { get; set; } = null!;
    public Guid GrantRevision { get; set; }
    public CleanupPlanStatus Status { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? ConfirmedAtUtc { get; set; }
    public Guid? ApplyJobId { get; set; }

    /// <summary>Hash of the plan, revision and included items. The user confirms the digest they reviewed.</summary>
    public string Digest { get; set; } = "";

    /// <summary>Suggested cleanup that didn't fit in this preview.</summary>
    public int Omitted { get; set; }

    /// <summary>
    /// The embedding model whose vectors grouped and protected this preview, or null when embeddings were disabled and
    /// the preview used exact patterns only.
    /// </summary>
    public string? SemanticModel { get; set; }

    /// <summary>The cosine similarity at or above which mail counted as similar in meaning.</summary>
    public double? SimilarityThreshold { get; set; }
    public List<CleanupPlanItem> Items { get; set; } = [];
}

internal sealed class CleanupPlanItem : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid PlanId { get; set; }
    public string ProviderMessageId { get; set; } = null!;
    public int ContentVersion { get; set; }
    public string? SourceFolderId { get; set; }
    public string? SourceFolderName { get; set; }
    public MailSuggestion Action { get; set; }

    /// <summary>The provider destination: an Outlook well-known folder or a Gmail label change.</summary>
    public string DestinationId { get; set; } = null!;
    public string GroupKey { get; set; } = null!;
    public string SenderKey { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Subject { get; set; } = "";
    public DateTimeOffset ReceivedAtUtc { get; set; }

    /// <summary>
    /// Null when the item shares its group's sender, subject pattern and destination. Otherwise the cosine similarity
    /// that joined its exact-pattern group to this one.
    /// </summary>
    public double? Similarity { get; set; }

    /// <summary>
    /// For an agent plan, the agent's short reason for the item's group. It's model output shaped by untrusted mail, so it
    /// is only shown as text, labelled as generated.
    /// </summary>
    public string? Reason { get; set; }
    public bool Excluded { get; set; }

    /// <summary>The owner explicitly skipped this item. Unlike automatic exclusions, it counts as a decline.</summary>
    public bool Declined { get; set; }
    public CleanupItemOutcome? Outcome { get; set; }
    public string? OutcomeReason { get; set; }

    /// <summary>
    /// Set only on the message checked for its group's one-click unsubscribe: the group's newest deleted message. Null on
    /// every other item.
    /// </summary>
    public OneClickUnsubscribeStatus? UnsubscribeStatus { get; set; }

    /// <summary>The verified endpoint, protected for this owner, mailbox and message. Sender data; never logged or shown.</summary>
    public string? UnsubscribeEndpointProtected { get; set; }

    /// <summary>The DKIM signing domain that covered the unsubscribe headers.</summary>
    public string? UnsubscribeDomain { get; set; }

    /// <summary>The owner approved the unsubscribe. It defaults to off and is part of the plan digest.</summary>
    public bool UnsubscribeSelected { get; set; }
    public CleanupUnsubscribeOutcome? UnsubscribeOutcome { get; set; }
}

/// <summary>
/// What the owner wants for one sender in one mailbox. <see cref="KeepAlways"/> is an explicit keep; repeated
/// declines with no approvals become a learned keep. Both are Taylor OS state only and can be forgotten.
/// </summary>
internal sealed class InboxSenderPreference : IOwnedEntity
{
    public const int LearnAfterDeclines = 2;

    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string SenderKey { get; set; } = null!;
    public bool KeepAlways { get; set; }
    public int ApprovedCleanups { get; set; }
    public int DeclinedCleanups { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public bool IsLearnedKeep => !KeepAlways && DeclinedCleanups >= LearnAfterDeclines && DeclinedCleanups > ApprovedCleanups;

    /// <summary>Preferences that leave a sender's mail alone. Mirrors <see cref="KeepAlways"/> or <see cref="IsLearnedKeep"/>.</summary>
    public static IQueryable<InboxSenderPreference> Keeping(IQueryable<InboxSenderPreference> preferences) =>
        preferences.Where(p => p.KeepAlways || (p.DeclinedCleanups >= LearnAfterDeclines && p.DeclinedCleanups > p.ApprovedCleanups));
}

/// <summary>
/// A copy of the embedding of mail the owner skipped or kept, learned for its sender's preference. While that
/// preference keeps the sender, mail close to any of these vectors is protected from cleanup too. Rows cascade with
/// the preference, so forgetting a sender or resetting a mailbox removes its learned vectors.
/// </summary>
internal sealed class InboxKeepVector : IOwnedEntity
{
    public const int MaxPerSender = 20;

    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string SenderKey { get; set; } = null!;
    public string ProviderMessageId { get; set; } = null!;
    public string Model { get; set; } = null!;
    public int Dimensions { get; set; }
    public Pgvector.Vector Vector { get; set; } = null!;
    public DateTimeOffset LearnedAtUtc { get; set; }
}
