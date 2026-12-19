namespace TayOs.Components.Panes;

public enum PaneInboxSort { Newest, Oldest, Sender, Subject }

public sealed record PaneInboxQuery(string? Mailbox, string? Search, bool UnreadOnly, PaneInboxSort Sort,
    IReadOnlyDictionary<PaneInboxGroup, int> Limits);

public sealed record PaneInboxOverview(IReadOnlyList<PaneInboxMailbox> Mailboxes, IReadOnlyList<PaneInboxPage> Groups, int NeedsYouTotal)
{
    public static PaneInboxOverview Empty { get; } = new([], [], 0);
    public PaneInboxPage Group(PaneInboxGroup group) => Groups.FirstOrDefault(page => page.Group == group) ?? new(group, 0, []);
}

/// <summary>A message similar in meaning to another in the same mailbox. Sender and subject are untrusted provider text.</summary>
public sealed record PaneSimilarMessage(string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc, double Similarity);

public interface IMailPaneInbox : IPaneInboxActions
{
    int PageSize { get; }
    Task<PaneInboxOverview> GetOverviewAsync(Guid ownerId, PaneInboxQuery query, CancellationToken ct);

    /// <summary>Whether the semantic Inbox index is configured, so "More like this" can be offered.</summary>
    bool SimilarityEnabled => false;

    /// <summary>The owner's closest messages to one message in the same mailbox, nearest first. Reads local state only.</summary>
    Task<IReadOnlyList<PaneSimilarMessage>> FindSimilarAsync(Guid ownerId, string alias, string messageId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaneSimilarMessage>>([]);
}

public enum PaneCleanupStatus { Prepared, Confirmed, Applying, Applied, Expired }

/// <summary>
/// Messages grouped by sender, normalized subject and destination, plus any groups joined by meaning. Sender and subject
/// are untrusted provider text; <paramref name="MatchReason"/> is Taylor OS text explaining why the items matched.
/// </summary>
public sealed record PaneCleanupGroup(string Key, string Sender, string Subject, string Destination, int Count, bool Excluded,
    int Moved, int Skipped, int Failed, int Unknown, string MatchReason = "")
{
    public PaneCleanupUnsubscribe? Unsubscribe { get; init; }
}

public sealed record PaneCleanupUnsubscribe(int Available, int Selected, int Succeeded, int Skipped, int Blocked, int Failed, int Unknown);

public sealed record PaneCleanupPlan(Guid Id, string MailboxAlias, PaneCleanupStatus Status, DateTimeOffset ExpiresAtUtc, string Digest,
    int Omitted, IReadOnlyList<PaneCleanupGroup> Groups, bool FromCopilot = false)
{
    public IEnumerable<PaneCleanupGroup> IncludedGroups => Groups.Where(group => !group.Excluded);
    public int Included => IncludedGroups.Sum(group => group.Count);
    public int UnsubscribeSelected => IncludedGroups.Sum(group => group.Unsubscribe?.Selected ?? 0);
}

public sealed record PaneSenderPreference(string Sender, bool KeepAlways, bool Learned, int Approved, int Declined);

/// <summary>A saved plain-language cleanup instruction. A null <paramref name="MailboxAlias"/> applies to every mailbox.</summary>
public sealed record PaneCleanupInstruction(Guid Id, string? MailboxAlias, string Name, string Text);

public enum PaneCleanupInstructionResult { Saved, Invalid, MailboxNotFound, LimitReached }

/// <summary>
/// Cleanup previews, sender keep rules and saved cleanup instructions for the owner's connected mailboxes. Nothing here
/// writes to a provider: only a confirmed ApplyCleanupPlan job does.
/// </summary>
public interface IMailPaneCleanup
{
    Task<PaneCleanupPlan?> GetLatestPlanAsync(Guid ownerId, string alias, CancellationToken ct);
    Task<PaneCleanupPlan?> ExcludeGroupAsync(Guid ownerId, Guid planId, string groupKey, bool keepSender, CancellationToken ct);
    Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(Guid ownerId, string alias, Guid planId, string groupKey, bool selected, CancellationToken ct);
    Task<bool> KeepSenderAsync(Guid ownerId, string alias, string messageId, CancellationToken ct);
    Task<IReadOnlyList<PaneSenderPreference>> ListPreferencesAsync(Guid ownerId, string alias, CancellationToken ct);
    Task<bool> ForgetSenderAsync(Guid ownerId, string alias, string sender, CancellationToken ct);
    Task<int> ResetPreferencesAsync(Guid ownerId, string alias, CancellationToken ct);

    /// <summary>The owner's instructions for every mailbox, then those for <paramref name="alias"/>.</summary>
    Task<IReadOnlyList<PaneCleanupInstruction>> ListInstructionsAsync(Guid ownerId, string alias, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaneCleanupInstruction>>([]);

    /// <summary>Saves an instruction for one mailbox, or for every mailbox when <paramref name="alias"/> is null.</summary>
    Task<PaneCleanupInstructionResult> SaveInstructionAsync(Guid ownerId, string? alias, string name, string text, CancellationToken ct) =>
        Task.FromResult(PaneCleanupInstructionResult.Invalid);

    Task<bool> DeleteInstructionAsync(Guid ownerId, Guid id, CancellationToken ct) => Task.FromResult(false);
}
