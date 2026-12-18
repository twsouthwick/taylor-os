namespace TayOs.Components.Panes;

public enum PaneInboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }
public enum PaneInboxSort { Newest, Oldest, Sender, Subject }

public sealed record PaneInboxQuery(string? Mailbox, string? Search, bool UnreadOnly, PaneInboxSort Sort,
    IReadOnlyDictionary<PaneInboxGroup, int> Limits);

public sealed record PaneInboxMailbox(string Alias, string DisplayName, string ProviderLabel,
    DateTimeOffset? LastSuccessAtUtc, string? LastError, bool NeverSynced, bool SyncFailed);

public sealed record PaneInboxMessage(string MailboxAlias, string MessageId, string Sender, string Subject,
    DateTimeOffset ReceivedAtUtc, bool IsRead, DateTimeOffset? HandledAtUtc, string? Rationale, string StatusLabel,
    int ThreadCount = 1);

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
