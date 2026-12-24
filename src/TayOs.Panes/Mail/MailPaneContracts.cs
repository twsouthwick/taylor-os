namespace TayOs.Components.Panes;

public enum PaneInboxSort { Newest, Oldest, Sender, Subject }

public sealed record PaneInboxQuery(string? Mailbox, string? Search, bool UnreadOnly, PaneInboxSort Sort,
    IReadOnlyDictionary<PaneInboxGroup, int> Limits)
{
    /// <summary>How many messages of the whole Inbox list to load.</summary>
    public int? InboxLimit { get; init; }
}

public sealed record PaneInboxOverview(IReadOnlyList<PaneInboxMailbox> Mailboxes, IReadOnlyList<PaneInboxPage> Groups, int NeedsYouTotal)
{
    public static PaneInboxOverview Empty { get; } = new([], [], 0);
    public PaneInboxPage Group(PaneInboxGroup group) => Groups.FirstOrDefault(page => page.Group == group) ?? new(group, 0, []);

    /// <summary>Every synced Inbox message matching the filters, in the query's order and without triage groups.</summary>
    public PaneInboxList Inbox { get; init; } = PaneInboxList.Empty;
}

public sealed record PaneInboxList(int Total, IReadOnlyList<PaneInboxMessage> Messages)
{
    public static PaneInboxList Empty { get; } = new(0, []);
}

/// <summary>A message similar in meaning to another in the same mailbox. Sender and subject are untrusted provider text.</summary>
public sealed record PaneSimilarMessage(string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc, double Similarity);

/// <summary>A saved message and the Inbox folder it's in now.</summary>
public sealed record PaneInboxSelection(PaneInboxGroup Group, PaneInboxMessage Message);

public interface IMailPaneInbox : IPaneInboxActions
{
    int PageSize { get; }
    Task<PaneInboxOverview> GetOverviewAsync(PaneInboxQuery query, CancellationToken ct);

    /// <summary>
    /// Reads one saved message through the named mailbox, independent of filters and paging. Null when it's missing or the
    /// mailbox can't read mail. Reads Taylor OS state only; it never marks mail read or calls the provider.
    /// </summary>
    Task<PaneInboxSelection?> GetMessageAsync(string alias, string messageId, CancellationToken ct);

    /// <summary>Whether the semantic Inbox index is configured, so "More like this" can be offered.</summary>
    bool SimilarityEnabled => false;

    /// <summary>The owner's closest messages to one message in the same mailbox, nearest first. Reads local state only.</summary>
    Task<IReadOnlyList<PaneSimilarMessage>> FindSimilarAsync(string alias, string messageId, CancellationToken ct) =>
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
    public string? SourceFolderName { get; init; }
    /// <summary>The group's verified one-click unsubscribe, or null when the group isn't deleted mail or wasn't checked yet.</summary>
    public PaneCleanupUnsubscribe? Unsubscribe { get; init; }
}

/// <summary>
/// A group's one-click unsubscribe. <paramref name="Domain"/> is the DKIM signing domain, set only when the status is
/// <see cref="OneClickUnsubscribeStatus.Available"/>; it is sender text.
/// </summary>
public sealed record PaneCleanupUnsubscribe(OneClickUnsubscribeStatus Status, string? Domain, bool Selected,
    CleanupUnsubscribeOutcome? Outcome);

public sealed record PaneCleanupPlan(Guid Id, string MailboxAlias, PaneCleanupStatus Status, DateTimeOffset ExpiresAtUtc, string Digest,
    int Omitted, IReadOnlyList<PaneCleanupGroup> Groups, bool FromCopilot = false)
{
    public IEnumerable<PaneCleanupGroup> IncludedGroups => Groups.Where(group => !group.Excluded);
    public int Included => IncludedGroups.Sum(group => group.Count);
    public int UnsubscribeSelected => IncludedGroups.Count(group => group.Unsubscribe is { Selected: true });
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
    Task<PaneCleanupPlan?> GetLatestPlanAsync(string alias, CancellationToken ct);
    Task<PaneCleanupPlan?> ExcludeGroupAsync(Guid planId, string groupKey, bool keepSender, CancellationToken ct);

    /// <summary>Approves or withdraws a group's verified one-click unsubscribe. Null when the preview can't change.</summary>
    Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string groupKey, bool selected, CancellationToken ct);
    Task<bool> KeepSenderAsync(string alias, string messageId, CancellationToken ct);
    Task<IReadOnlyList<PaneSenderPreference>> ListPreferencesAsync(string alias, CancellationToken ct);
    Task<bool> ForgetSenderAsync(string alias, string sender, CancellationToken ct);
    Task<int> ResetPreferencesAsync(string alias, CancellationToken ct);

    /// <summary>The owner's instructions for every mailbox, then those for <paramref name="alias"/>.</summary>
    Task<IReadOnlyList<PaneCleanupInstruction>> ListInstructionsAsync(string alias, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaneCleanupInstruction>>([]);

    /// <summary>Saves an instruction for one mailbox, or for every mailbox when <paramref name="alias"/> is null.</summary>
    Task<PaneCleanupInstructionResult> SaveInstructionAsync(string? alias, string name, string text, CancellationToken ct) =>
        Task.FromResult(PaneCleanupInstructionResult.Invalid);

    Task<bool> DeleteInstructionAsync(Guid id, CancellationToken ct) => Task.FromResult(false);
}
