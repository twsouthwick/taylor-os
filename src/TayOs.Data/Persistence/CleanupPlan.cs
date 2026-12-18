using TayOs.Services;

namespace TayOs.Data;

internal enum CleanupPlanStatus { Prepared, Confirmed, Applying, Applied, Expired }

internal enum CleanupItemOutcome { Attempting, Moved, Skipped, Failed }

/// <summary>
/// An owner's cleanup preview for one connection. It binds the grant revision, each exact message and content
/// version, and each destination. Only a confirmed plan can be applied, by the one ApplyCleanupPlan job that
/// confirmed it, and it never returns to <see cref="CleanupPlanStatus.Prepared"/>, so it can't be replayed.
/// </summary>
internal sealed class CleanupPlan
{
    public Guid OwnerId { get; set; }

    /// <summary>The BuildCleanupPreview job that prepared this plan.</summary>
    public Guid Id { get; set; }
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
    public List<CleanupPlanItem> Items { get; set; } = [];
}

internal sealed class CleanupPlanItem
{
    public Guid OwnerId { get; set; }
    public Guid PlanId { get; set; }
    public string ProviderMessageId { get; set; } = null!;
    public int ContentVersion { get; set; }
    public MailSuggestion Action { get; set; }

    /// <summary>The provider destination: an Outlook well-known folder or a Gmail label change.</summary>
    public string DestinationId { get; set; } = null!;
    public string GroupKey { get; set; } = null!;
    public string SenderKey { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Subject { get; set; } = "";
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public bool Excluded { get; set; }
    public CleanupItemOutcome? Outcome { get; set; }
    public string? OutcomeReason { get; set; }
}

/// <summary>
/// What the owner wants for one sender in one mailbox. <see cref="KeepAlways"/> is an explicit keep; repeated
/// declines with no approvals become a learned keep. Both are Taylor OS state only and can be forgotten.
/// </summary>
internal sealed class InboxSenderPreference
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
