using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using TayOs.Mail;
using TayOs.Models;

namespace TayOs.Components.Panes.Mail;

public sealed record MailFiltersData(IReadOnlyList<PaneInboxMailbox> Mailboxes, MailInboxFilter Filter, EventCallback OnChanged);

public sealed record MailSectionTabsData(bool Analysis, EventCallback<bool> OnSelect);

/// <summary>
/// The Mail rail. On the Inbox tab (<paramref name="Analysis"/> false) it lists the Inbox and synced folders; on the
/// Analysis tab it lists the triage folders, Briefing and Cleanup.
/// </summary>
public sealed record MailRailData(bool Analysis, PaneInboxOverview Overview, bool ShowFolders, MailView View, PaneInboxGroup Folder,
    EventCallback<PaneInboxGroup> OnOpenFolder, EventCallback<MailView> OnShowView, IReadOnlyList<MailboxCardData> Mailboxes,
    IReadOnlyList<WatchedFolderRoute> WatchedFolders, MailFolderKey? ActiveFolder, EventCallback<MailFolderKey> OnOpenWatched)
{
    public MailFiltersData? Filters { get; init; }
}

public sealed record MailboxCardData(PaneInboxMailbox Mailbox, string Freshness, bool Syncing, bool Classifying,
    bool RequestPending, EventCallback OnSync, EventCallback OnClassify);

public sealed record MailMessageListData(PaneInboxGroup? Group, int? Total, ItemsProviderDelegate<PaneInboxMessage> ItemsProvider,
    (string Alias, string MessageId)? SelectedKey, DateTimeOffset Now, int Revision, EventCallback<PaneInboxMessage> OnSelect)
{
    public string? FolderTitle { get; init; }
    public string EmptyText { get; init; } = "Nothing here.";

    /// <summary>Whether rows show their triage status; the plain Inbox list doesn't.</summary>
    public bool ShowsStatus { get; init; } = true;
}

public sealed record WatchedFolderSearchData(string Search, EventCallback<string> OnSearch);

public sealed record WatchedFolderReadingData(SavedFolderReading? Reading, bool Loading, string? Notice);

/// <summary>
/// The reading pane. With a <paramref name="Group"/> it's the Analysis tab's, with triage status and actions; without one
/// it shows the message as the plain Inbox does.
/// </summary>
public sealed record ReadingPaneData(PaneInboxGroup? Group, PaneInboxMessage? Message)
{
    public bool Summarizing { get; init; }
    public WorkItemProgress? Summary { get; init; }
    public bool ShowsSimilar { get; init; }
    public IReadOnlyList<PaneSimilarMessage>? Similar { get; init; }
    public EventCallback<bool> OnSummarize { get; init; }
    public EventCallback OnSetHandled { get; init; }
    public EventCallback OnKeepSender { get; init; }
    public EventCallback OnToggleSimilar { get; init; }
    public PaneCardActions? CardActions { get; init; }

    /// <summary>A linked message is being read from its mailbox.</summary>
    public bool Loading { get; init; }

    /// <summary>A linked message is missing or its mailbox can't read it.</summary>
    public bool Unavailable { get; init; }

    /// <summary>Returns from an unavailable message to the Mail list.</summary>
    public EventCallback OnBack { get; init; }
}

public sealed record CleanupMailboxData(PaneInboxMailbox Mailbox, MailCleanupState State,
    EventCallback<Guid?> OnReview, EventCallback<PaneCleanupPlan> OnApply);

public sealed record MailSettingsData(string SelectedAlias, string StatusMessage, bool CanSelect, bool CanQueue,
    IReadOnlyList<RecommendationItem> Recommendations, string? JobMessage,
    EventCallback OnSelectWorkIQ, EventCallback OnSelectPersonal, EventCallback OnClassify, EventCallback OnSummarize);

public sealed record InboxBriefingData(string? InitialMailbox, EventCallback AttentionChanged);
