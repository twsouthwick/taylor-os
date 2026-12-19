namespace TayOs.Components.Panes;

public enum PaneInboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }

public sealed record PaneInboxMailbox(string Alias, string DisplayName, string ProviderLabel,
    DateTimeOffset? LastSuccessAtUtc, string? LastError, bool NeverSynced, bool SyncFailed, bool CleanupEnabled = false);

public sealed record PaneInboxMessage(string MailboxAlias, string MessageId, string Sender, string Subject,
    DateTimeOffset ReceivedAtUtc, bool IsRead, DateTimeOffset? HandledAtUtc, string? Rationale, string StatusLabel,
    int ThreadCount = 1, string? LeftAloneReason = null)
{
    public int ContentVersion { get; init; }
    public string? BriefingWhy { get; init; }
    public string? BriefingSummary { get; init; }
}

public sealed record PaneInboxPage(PaneInboxGroup Group, int Total, IReadOnlyList<PaneInboxMessage> Messages)
{
    public bool HasMore => Messages.Count < Total;
}

public sealed record PaneInboxToday(IReadOnlyList<PaneInboxMailbox> Mailboxes, PaneInboxPage NeedsYou)
{
    public const int DisplayLimit = 6;
}

public interface IPaneInboxActions
{
    Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct);
}

public enum PaneInboxDismissal { Handled, NotForMe }

public interface ITodayPaneInbox
{
    Task<PaneInboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct);
    Task<Func<CancellationToken, Task<bool>>?> DismissAsync(Guid ownerId, PaneInboxMessage message, PaneInboxDismissal action,
        CancellationToken ct);
}
