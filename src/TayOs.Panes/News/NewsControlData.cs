using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

public sealed record NewsRailData(IReadOnlyList<NewsSubscriptionView> Feeds, IReadOnlyList<NewsDigestEntry> Digest,
    NewsView View, EventCallback<NewsView> ViewChanged);

public sealed record NewsNoticesData(string? Status, string? Error, WorkItemProgress? ActiveRefresh, WorkItemProgress? LatestRefresh);

/// <param name="ExcerptOnlyFeeds">Listed sources whose every story is a feed excerpt, keyed by subscription with their titles.
/// The list says so once for each of them instead of on every row.</param>
public sealed record StoryListData(IReadOnlyList<NewsDigestEntry> Entries, (Guid Feed, string Key)? Selected,
    EventCallback<NewsDigestEntry> OnSelected)
{
    public IReadOnlyDictionary<Guid, string> ExcerptOnlyFeeds { get; init; } = new Dictionary<Guid, string>();
}

public sealed record StoryDetailData(NewsDigestEntry? Entry, bool AllowsArticleText);

public sealed record SubscriptionToolsData(bool Busy, bool PreviewOpen, int AddFormKey, int FileInputKey, EventCallback<string> OnAdd,
    EventCallback OnAddPrivate, EventCallback<InputFileChangeEventArgs> OnPreview);

public sealed record OpmlListsData(IReadOnlyList<NewsOpmlListView> Lists, bool Busy, Guid? Unfollowing, EventCallback<string> OnFollow,
    EventCallback<NewsOpmlListView> OnStartUnfollow, EventCallback<NewsOpmlListView> OnConfirmUnfollow, EventCallback OnCancelUnfollow)
{
    public EventCallback<NewsOpmlListView> OnResume { get; init; }
}

/// <summary>The registered source helpers, the chosen one, and its candidates and unsaved preview.</summary>
public sealed record SourceHelpersData(IReadOnlyList<NewsSourceHelperView> Helpers, string Selected, bool Busy,
    IReadOnlyList<NewsSourceCandidateView>? Candidates, NewsFeedPreview? Preview)
{
    public EventCallback<string> OnSelect { get; init; }
    public EventCallback<string> OnResolve { get; init; }
    public EventCallback<NewsSourceCandidateView> OnPreview { get; init; }
    public EventCallback OnFollow { get; init; }
    public EventCallback OnCancelPreview { get; init; }
}

public sealed record OpmlPreviewData(NewsImportPreview Preview, bool Busy, EventCallback OnConfirm, EventCallback OnCancel);

/// <summary>The open credential form. Change <paramref name="FormKey"/> to clear its typed values.</summary>
public sealed record NewsCredentialFormData(NewsCredentialUse Use, string Target, bool TargetLocked, NewsCredentialScheme Scheme,
    bool Busy, int FormKey, EventCallback<CredentialSubmission> OnSave, EventCallback OnCancel);

public sealed record FeedListData(IReadOnlyList<NewsSubscriptionView> Feeds, Guid? Selected,
    EventCallback<NewsSubscriptionView> OnSelected, PaneButton Refresh);

public sealed record FeedDetailData(NewsSubscriptionView? Feed, bool Busy, string? ListTitle, bool Editing, bool Removing)
{
    public bool AccessOpen { get; init; }
    public NewsCredentialView? FeedCredential { get; init; }
    public NewsCredentialView? ArticleCredential { get; init; }
    public NewsCredentialFormData? CredentialForm { get; init; }
    public EventCallback OnEdit { get; init; }
    public EventCallback OnResume { get; init; }
    public EventCallback<FeedEdit> OnSaveEdit { get; init; }
    public EventCallback OnCancelEdit { get; init; }
    public EventCallback OnStartRemoval { get; init; }
    public EventCallback OnConfirmRemoval { get; init; }
    public EventCallback OnCancelRemoval { get; init; }
    public EventCallback<NewsCredentialUse> OnStartCredential { get; init; }
    public EventCallback<NewsCredentialView> OnRevoke { get; init; }
    public EventCallback<NewsCredentialView> OnConsent { get; init; }
}

public sealed record PublisherListData(IReadOnlyList<NewsPublisherView> Publishers, bool Busy, bool CanAdd, int FormKey,
    string? Editing, string? Removing)
{
    public EventCallback<NewsPublisherInput> OnAdd { get; init; }
    public EventCallback<NewsPublisherView> OnStartEdit { get; init; }
    public EventCallback OnCancelEdit { get; init; }
    public EventCallback<(NewsPublisherView Publisher, NewsPublisherInput Input)> OnSave { get; init; }
    public EventCallback<NewsPublisherView> OnStartRemove { get; init; }
    public EventCallback OnCancelRemove { get; init; }
    public EventCallback<NewsPublisherView> OnRemove { get; init; }
}

/// <summary>The grouped digest's controller-owned state, the latest digest run and its typed commands.</summary>
public sealed record GroupedNewsDigestData(Guid Owner, GroupedNewsDigestState State, WorkItemProgress? LatestJob, bool Busy,
    int PreferenceFormKey, EventCallback OnRefresh, EventCallback OnRetry, EventCallback<NewsPreferenceChange> OnChange,
    EventCallback OnReset);
