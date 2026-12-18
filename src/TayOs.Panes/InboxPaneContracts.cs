namespace TayOs.Components.Panes;

public enum PaneInboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }
public enum PaneInboxSort { Newest, Oldest, Sender, Subject }

public sealed record PaneInboxQuery(string? Mailbox, string? Search, bool UnreadOnly, PaneInboxSort Sort,
    IReadOnlyDictionary<PaneInboxGroup, int> Limits);

public sealed record PaneInboxMailbox(string Alias, string DisplayName, string ProviderLabel,
    DateTimeOffset? LastSuccessAtUtc, string? LastError, bool NeverSynced, bool SyncFailed, bool CleanupEnabled = false);

public sealed record PaneInboxMessage(string MailboxAlias, string MessageId, string Sender, string Subject,
    DateTimeOffset ReceivedAtUtc, bool IsRead, DateTimeOffset? HandledAtUtc, string? Rationale, string StatusLabel,
    int ThreadCount = 1, string? LeftAloneReason = null);

public sealed record PaneInboxPage(PaneInboxGroup Group, int Total, IReadOnlyList<PaneInboxMessage> Messages)
{
    public bool HasMore => Messages.Count < Total;
}

public sealed record PaneInboxToday(IReadOnlyList<PaneInboxMailbox> Mailboxes, PaneInboxPage NeedsYou);

public sealed record PaneInboxOverview(IReadOnlyList<PaneInboxMailbox> Mailboxes, IReadOnlyList<PaneInboxPage> Groups, int NeedsYouTotal)
{
    public static PaneInboxOverview Empty { get; } = new([], [], 0);
    public PaneInboxPage Group(PaneInboxGroup group) => Groups.FirstOrDefault(page => page.Group == group) ?? new(group, 0, []);
}

public interface IPaneInboxActions
{
    Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct);
}

public interface IMailPaneInbox : IPaneInboxActions
{
    int PageSize { get; }
    Task<PaneInboxOverview> GetOverviewAsync(Guid ownerId, PaneInboxQuery query, CancellationToken ct);
}

public interface ITodayPaneInbox : IPaneInboxActions
{
    Task<PaneInboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct);
}

public enum PaneCleanupStatus { Prepared, Confirmed, Applying, Applied, Expired }

/// <summary>Messages grouped by sender, normalized subject and destination. Sender and subject are untrusted provider text.</summary>
public sealed record PaneCleanupGroup(string Key, string Sender, string Subject, string Destination, int Count, bool Excluded,
    int Moved, int Skipped, int Failed, int Unknown);

public sealed record PaneCleanupPlan(Guid Id, string MailboxAlias, PaneCleanupStatus Status, DateTimeOffset ExpiresAtUtc, string Digest,
    int Omitted, IReadOnlyList<PaneCleanupGroup> Groups)
{
    public IEnumerable<PaneCleanupGroup> IncludedGroups => Groups.Where(group => !group.Excluded);
    public int Included => IncludedGroups.Sum(group => group.Count);
}

public sealed record PaneSenderPreference(string Sender, bool KeepAlways, bool Learned, int Approved, int Declined);

/// <summary>
/// Cleanup previews and sender keep rules for the owner's connected mailboxes. Nothing here writes to a provider:
/// only a confirmed ApplyCleanupPlan job does.
/// </summary>
public interface IMailPaneCleanup
{
    Task<PaneCleanupPlan?> GetLatestPlanAsync(Guid ownerId, string alias, CancellationToken ct);
    Task<PaneCleanupPlan?> ExcludeGroupAsync(Guid ownerId, Guid planId, string groupKey, bool keepSender, CancellationToken ct);
    Task<bool> KeepSenderAsync(Guid ownerId, string alias, string messageId, CancellationToken ct);
    Task<IReadOnlyList<PaneSenderPreference>> ListPreferencesAsync(Guid ownerId, string alias, CancellationToken ct);
    Task<bool> ForgetSenderAsync(Guid ownerId, string alias, string sender, CancellationToken ct);
    Task<int> ResetPreferencesAsync(Guid ownerId, string alias, CancellationToken ct);
}
