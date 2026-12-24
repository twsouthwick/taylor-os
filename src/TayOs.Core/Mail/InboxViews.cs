using TayOs.Models;

namespace TayOs.Mail;

public enum InboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }

public sealed record InboxMailboxView(
    string Alias, string Provider, string DisplayName, InboxSyncStatus Status,
    DateTimeOffset? LastSuccessAtUtc, DateTimeOffset? LastAttemptAtUtc, string? LastError, bool CanMoveMail = false)
{
    public bool CanReadMail { get; init; } = true;
}

public sealed record InboxMessageView(
    string MailboxAlias, string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc, bool IsRead,
    DateTimeOffset? HandledAtUtc, MailCategory? Attention, MailSuggestion? Suggestion, string? Rationale, int ThreadCount = 1,
    SenderKeep SenderKeep = SenderKeep.None)
{
    public int ContentVersion { get; init; }
    public string? FolderName { get; init; }

    public InboxGroup Group => HandledAtUtc is not null ? InboxGroup.LeftAlone
        : NeedsAttention(Attention) ? InboxGroup.NeedsYou
        : Attention == MailCategory.NotForMe ? InboxGroup.LeftAlone
        : SenderKeep != SenderKeep.None ? InboxGroup.LeftAlone
        : Suggestion is MailSuggestion.Archive or MailSuggestion.Delete ? InboxGroup.SuggestedCleanup
        : InboxGroup.LeftAlone;

    public string StatusLabel => HandledAtUtc is not null ? "Handled"
        : Attention == MailCategory.NotForMe ? "Not for me"
        : Attention is null ? "Not classified yet"
        : Group switch
        {
            InboxGroup.NeedsYou => Attention switch
            {
                MailCategory.Reply => "Reply",
                MailCategory.TakeAction => "Take action",
                MailCategory.Verify => "Verify",
                MailCategory.NeedsMe => "Needs me",
                _ => "Read"
            },
            InboxGroup.SuggestedCleanup => Suggestion == MailSuggestion.Delete ? "Suggested: delete" : "Suggested: archive",
            _ => SenderKeep != SenderKeep.None ? "Kept" : "Left alone"
        };

    /// <summary>Why a message in Left alone isn't suggested for cleanup; null in the other groups.</summary>
    public string? LeftAloneReason => Group != InboxGroup.LeftAlone ? null
        : HandledAtUtc is not null ? "You marked this handled in Taylor OS."
        : Attention == MailCategory.NotForMe ? "You marked this as not for you."
        : Attention is null ? "Not classified yet. Classify with Copilot to get suggestions."
        : SenderKeep == SenderKeep.Always ? "You chose to always keep mail from this sender in this mailbox."
        : SenderKeep == SenderKeep.Learned ? "Taylor OS learned to keep this sender because you declined its cleanup before."
        : "Copilot suggested keeping it.";

    public static bool NeedsAttention(MailCategory? attention) => attention is not (null or MailCategory.None or MailCategory.NotForMe);
}

/// <summary>Whether a keep rule protects the sender's mail in its mailbox.</summary>
public enum SenderKeep { None, Always, Learned }

public enum InboxSort { Newest, Oldest, Sender, Subject }

/// <summary>
/// Mail tab filters. They run in the database before each group is limited, so every saved message stays
/// reachable; raise a group's limit to page through older items.
/// </summary>
public sealed record InboxQuery(
    string? Mailbox = null, string? Search = null, bool UnreadOnly = false, InboxSort Sort = InboxSort.Newest,
    IReadOnlyDictionary<InboxGroup, int>? Limits = null)
{
    public const int PageSize = 50;
    public int LimitFor(InboxGroup group) => Math.Clamp(Limits?.GetValueOrDefault(group, PageSize) ?? PageSize, 1, 10_000);

    /// <summary>How many messages of the whole Inbox, across every group, to return.</summary>
    public int InboxLimit { get; init; } = PageSize;
    public int LimitForInbox() => Math.Clamp(InboxLimit, 1, 10_000);
}

public sealed record InboxOverview(IReadOnlyList<InboxMailboxView> Mailboxes, IReadOnlyList<InboxGroupPage> Groups, int NeedsYouTotal)
{
    public static InboxOverview Empty { get; } = new([], [], 0);
    public IReadOnlyList<InboxMessageView> Messages => Groups.SelectMany(g => g.Messages).ToList();
    public InboxGroupPage Group(InboxGroup group) => Groups.FirstOrDefault(g => g.Group == group) ?? new(group, 0, []);

    /// <summary>The whole filtered Inbox in the query's sort order, without triage grouping or watched-folder mail.</summary>
    public InboxListPage Inbox { get; init; } = InboxListPage.Empty;
}

public sealed record InboxListPage(int Total, IReadOnlyList<InboxMessageView> Messages)
{
    public static InboxListPage Empty { get; } = new(0, []);
}

public sealed record InboxGroupPage(InboxGroup Group, int Total, IReadOnlyList<InboxMessageView> Messages)
{
    public bool HasMore => Messages.Count < Total;
}

public sealed record InboxToday(IReadOnlyList<InboxMailboxView> Mailboxes, InboxGroupPage NeedsYou);

public enum InboxSyncStatus { NeverSynced, Succeeded, Failed, Reconnect, Cancelled }

public enum InboxDisposition { Handled, NotForMe, NeedsMe }

public sealed record InboxAttentionUndo(string Alias, string MessageId, int ContentVersion, Guid GrantRevision,
    InboxDisposition Disposition, DateTimeOffset ChangedAt, MailCategory? Attention, DateTimeOffset? ClassifiedAt);

/// <summary>The current owner's synced Inbox copy, for the Mail and Today panes. Writes change Taylor OS state only.</summary>
public interface IMailInbox
{
    Task<InboxOverview> GetOverviewAsync(InboxQuery query, CancellationToken ct);

    /// <summary>
    /// Reads one saved message from the named mailbox, regardless of filters or paging. Null when the owner has no such
    /// message or the mailbox can no longer read mail. Reads Taylor OS state only.
    /// </summary>
    Task<InboxMessageView?> GetMessageAsync(string alias, string messageId, CancellationToken ct);

    /// <summary>Marks or unmarks a message as handled. This is Taylor OS state only and never reaches the provider.</summary>
    Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct);

    Task<InboxToday> GetTodayAsync(CancellationToken ct);

    /// <summary>Marks a message that needs the owner as handled or not for them. Null when it changed or no longer needs them.</summary>
    Task<InboxAttentionUndo?> DismissAsync(string alias, string messageId, int contentVersion, InboxDisposition disposition,
        CancellationToken ct);

    Task<bool> UndoDismissalAsync(InboxAttentionUndo undo, CancellationToken ct);
}

/// <summary>The current owner's Inbox briefings, read from the synced Inbox copy and its automatic triage.</summary>
public interface IInboxBriefings
{
    Task<IReadOnlyList<InboxMailboxView>> MailboxesAsync(CancellationToken ct);
    Task<InboxBriefing?> ReadAsync(string alias, CancellationToken ct);
    Task<InboxDigestSummary?> ReadDigestAsync(string alias, CancellationToken ct);
    Task<InboxBriefing?> ReadAutomaticPageAsync(string alias, int offset, int count, CancellationToken ct);

    /// <summary>
    /// Applies the owner's edit to the briefing with <paramref name="revision"/>. Returns false when the briefing changed or
    /// <paramref name="update"/> declines.
    /// </summary>
    Task<bool> UpdateAsync(string alias, Guid revision, Func<InboxBriefing, InboxBriefing?> update, CancellationToken ct);
}

/// <summary>Saved Inbox data for read-only views, without calling the provider.</summary>
public interface ISavedTodayInbox
{
    Task<InboxToday> ReadNeedsYouAsync(CancellationToken ct);
    Task<InboxBriefing?> ReadBriefingAsync(string alias, CancellationToken ct);
}

/// <summary>The owner's consent to automatic Inbox triage, per mailbox and grant.</summary>
public interface IInboxTriage
{
    Task<InboxTriageStatus?> StatusAsync(string alias, CancellationToken ct);

    /// <summary>
    /// Turns automatic triage on or off for the grant the owner was shown. Returns false when the account changed since.
    /// </summary>
    Task<bool> SetConsentAsync(string alias, Guid disclosedGrant, bool enabled, CancellationToken ct);
}

/// <summary>Identifies one synced version of a message, as <see cref="MailContent.Id"/> does.</summary>
public static class InboxContent
{
    public static string Id(string alias, int contentVersion, string messageId) => $"{alias}:{contentVersion}:{messageId}";
}
