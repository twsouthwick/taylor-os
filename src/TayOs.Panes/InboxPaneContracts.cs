namespace TayOs.Components.Panes;

public enum PaneInboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }

public sealed record PaneInboxMailbox(string Alias, string DisplayName, string ProviderLabel,
    DateTimeOffset? LastSuccessAtUtc, string? LastError, bool NeverSynced, bool SyncFailed, bool CanMoveMail = false)
{
    public bool CanReadMail { get; init; } = true;
}

public sealed record PaneInboxMessage(string MailboxAlias, string MessageId, string Sender, string Subject,
    DateTimeOffset ReceivedAtUtc, bool IsRead, DateTimeOffset? HandledAtUtc, string? Rationale, string StatusLabel,
    int ThreadCount = 1, string? LeftAloneReason = null)
{
    public int ContentVersion { get; init; }
    public string? FolderName { get; init; }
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
    Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct);
}

public enum PaneInboxDismissal { Handled, NotForMe }

public interface ITodayPaneInbox
{
    Task<PaneInboxToday> GetTodayAsync(CancellationToken ct);
    Task<Func<CancellationToken, Task<bool>>?> DismissAsync(PaneInboxMessage message, PaneInboxDismissal action,
        CancellationToken ct);
}
