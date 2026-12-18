namespace TayOs.Components.Panes;

public enum PaneInboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }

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

public interface IPaneInboxActions
{
    Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct);
}

public interface ITodayPaneInbox : IPaneInboxActions
{
    Task<PaneInboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct);
}
