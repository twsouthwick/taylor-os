using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

public sealed class NewsTab : ControlPane
{
    [CascadingParameter] private Task<AuthenticationState> AuthenticationStateTask { get; set; } = default!;

    [Inject] private INewsSubscriptionStore Subscriptions { get; set; } = default!;
    [Inject] private INewsCredentialSettings Credentials { get; set; } = default!;
    [Inject] private INewsPublisherSettings PublisherSettings { get; set; } = default!;
    [Inject] private IAgentOrchestratorService Orchestrator { get; set; } = default!;
    [Inject] private INewsDigestRuns DigestRuns { get; set; } = default!;
    [Inject] private IServiceProvider Services { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<NewsTab> Logger { get; set; } = default!;

    private NewsPaneState _state = default!;
    private NewsView _view = NewsView.AllStories;
    private (Guid Feed, string Key)? _story;
    private Guid? _feed;
    private bool _inSetup, _detailRequested;

    private static readonly PaneDestination Reader = new(NewsPaneView.PaneId);
    private bool HasSavedSources => _state.Feeds is { Count: > 0 } || _state.OpmlLists.Count > 0;

    // Created when the grouped digest opens and disposed when it closes, so each visit reloads the saved digest.
    private GroupedNewsDigestState? _digest;
    private int _preferenceFormKey;

    protected override string? Badge => !_inSetup && _state.Digest is { Count: > 0 } digest ? $"{digest.Count} stories" : null;

    protected override string? RailSummary => _state.Owner is null ? null : _view.Kind switch
    {
        NewsViewKind.GroupedDigest => "Grouped digest",
        NewsViewKind.Subscriptions => "Subscriptions",
        NewsViewKind.Publishers => "Publishers",
        _ => _view.Feed is { } feed ? _state.Feeds?.FirstOrDefault(item => item.Id == feed)?.Title ?? "Stories" : "All stories",
    };

    protected override string DetailBackLabel => _view.Kind == NewsViewKind.Subscriptions ? "Back to subscriptions" : "Back to stories";
    protected override EventCallback DetailBack => Handle(() => Run(() => _detailRequested = false));

    private IReadOnlyList<NewsDigestEntry> Stories =>
        (_state.Digest ?? []).Where(entry => _view.Feed is not { } feed || entry.SubscriptionId == feed).ToArray();

    protected override async Task OnInitializedAsync()
    {
        _inSetup = Navigation?.Current == NewsPaneView.Setup;
        _state = new NewsPaneState(Subscriptions, Credentials, PublisherSettings, Orchestrator, DigestRuns, Failures, Logger);
        // Feed refreshes publish this when they save stories.
        Watch(ChangeTopic.News, _state.ReloadChangedAsync);
        await _state.InitializeAsync((await AuthenticationStateTask).User, Context.WorkItems);
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_state is null)
        {
            return;
        }
        var inSetup = Navigation?.Current == NewsPaneView.Setup;
        if (_inSetup != inSetup)
        {
            _inSetup = inSetup;
            _state.ClearSetupResult();
            if (!_inSetup && _detailRequested && HasSelectedDetail())
                ShowDetail();
        }
        await _state.SyncJobsAsync(Context.WorkItems);
        await UpdateDigestAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var owner = _state.Owner;
        if (_inSetup)
            yield return PaneControl.For<PaneSetupHeader, string>("news-setup", PaneRegion.Intro, NewsPaneView.SetupTitle);
        // Feed refresh progress belongs with stories and subscriptions; the grouped digest reports its own refresh.
        var feedRefresh = owner is not null && (_inSetup || _view.Kind is NewsViewKind.Stories or NewsViewKind.Subscriptions);
        var status = _inSetup && _state.SetupResult is not null ? null : _state.Status;
        var notices = new NewsNoticesData(status, _state.Error, feedRefresh ? _state.ActiveRefresh : null,
            feedRefresh ? _state.LatestRefresh : null);
        var noticeRegion = !_inSetup && _view.Kind == NewsViewKind.Subscriptions ? PaneRegion.CommandInfo : PaneRegion.Top;
        yield return PaneControl.For<NewsNotices, NewsNoticesData>("news-notices", noticeRegion, notices) with
        {
            Visible = notices is not { Status: null, Error: null, ActiveRefresh: null, LatestRefresh: null },
        };
        if (owner is null)
        {
            yield break;
        }

        if (_inSetup)
        {
            if (_state.SetupResult is { } result)
                yield return new PaneStateControl("news-source-saved", PaneRegion.Top, PaneStateKind.Notice, result,
                    new("Read News", Handle(OpenStoriesAsync)));
            if (!_state.Busy && HasSavedSources && (_state.SetupResult is null || _view != NewsView.AllStories))
                yield return PaneControl.For<PaneDestinationLink, (string, PaneDestination?)>("news-return", PaneRegion.Intro,
                    ("Back to News", Reader));
        }
        else
        {
            if (Navigation is not null)
                yield return PaneControl.For<PaneDestinationLink, (string, PaneDestination?)>("news-follow-sources", PaneRegion.CommandActions,
                    (NewsPaneView.SetupTitle, NewsPaneView.Setup));
            yield return PaneControl.For<NewsRail, NewsRailData>("news-views", PaneRegion.Rail,
                new(_state.Feeds ?? [], _state.Digest ?? [], _state.Publishers.Count,
                    _state.Publishers.Count > 0 || _state.CanAddPublishers, _view, Handle<NewsView>(SelectViewAsync)));
        }

        if (_state.Feeds is not { } feeds)
        {
            yield return _state.Busy
                ? new PaneStateControl("loading", PaneRegion.Main, PaneStateKind.Loading, "Loading subscriptions…")
                : new PaneStateControl("load-failed", PaneRegion.Main, PaneStateKind.Error, "Subscriptions couldn't be loaded.",
                    new("Retry loading subscriptions", Handle(_state.RetryLoadAsync)));
            yield break;
        }

        var controls = _inSetup ? SubscriptionSetupControls(setupOnly: true) : _view.Kind switch
        {
            NewsViewKind.GroupedDigest => GroupedDigestControls(owner.Value),
            NewsViewKind.Stories => StoryControls(),
            NewsViewKind.Subscriptions => SubscriptionControls(feeds),
            NewsViewKind.Publishers => PublisherControls(),
            _ => [],
        };
        foreach (var control in controls)
        {
            yield return control;
        }
    }

    private IEnumerable<PaneControl> GroupedDigestControls(Guid owner)
    {
        if (_digest is { } digest)
        {
            yield return PaneControl.For<GroupedNewsDigestView, GroupedNewsDigestData>("grouped-digest", PaneRegion.Main,
                new(owner, digest, _state.LatestDigest, _state.Busy, _preferenceFormKey, Handle(_state.RefreshDigestAsync),
                    Handle(digest.ReloadAsync),
                    Handle<NewsPreferenceChange>(change => digest.ChangeAsync(change, () => _preferenceFormKey++)),
                    Handle(digest.ResetAsync)));
        }
    }

    private IEnumerable<PaneControl> StoryControls()
    {
        var stories = Stories;
        yield return stories.Count > 0
            ? PaneControl.For<StoryList, StoryListData>("stories", PaneRegion.Main, new(stories, _story,
                Handle<NewsDigestEntry>(entry => Run(() =>
                {
                    _story = (entry.SubscriptionId, entry.Key);
                    OpenDetail();
                }))))
            : _state.Digest is null
                ? new PaneStateControl("loading-stories", PaneRegion.Main, PaneStateKind.Loading, "Loading stories…")
                : new PaneStateControl("no-stories", PaneRegion.Main, PaneStateKind.Empty,
                    HasSavedSources
                        ? "No saved news entries yet. Open Subscriptions to check refresh status or refresh your feeds."
                        : "No saved news entries yet. Follow a feed in Subscriptions, then choose Refresh feeds there.",
                    new("Open Subscriptions", Handle(() => SelectViewAsync(new(NewsViewKind.Subscriptions)))));
        var selected = stories.FirstOrDefault(entry => (entry.SubscriptionId, entry.Key) == _story);
        yield return PaneControl.For<StoryDetail, StoryDetailData>("story-detail", PaneRegion.Detail,
            new(selected, selected is not null && _state.AllowsArticleText(selected)));
    }

    private IEnumerable<PaneControl> SubscriptionSetupControls(bool setupOnly)
    {
        var busy = _state.Busy;
        yield return PaneControl.For<SubscriptionTools, SubscriptionToolsData>("subscription-tools", PaneRegion.Main,
            new(busy, _state.Preview is not null, _state.AddFormKey, _state.FileInputKey, Handle<string>(_state.AddAsync),
                Handle(() => Run(() => _state.StartCredential(null, NewsCredentialUse.Feed))),
                Handle<InputFileChangeEventArgs>(_state.PreviewAsync)));
        // Re-keying the control clears the list URL after a successful follow.
        yield return PaneControl.For<OpmlLists, OpmlListsData>($"opml-lists-{_state.OpmlFormKey}", PaneRegion.Main,
            new(setupOnly ? [] : _state.OpmlLists, busy, _state.Unfollowing, Handle<string>(_state.FollowOpmlAsync),
                Handle<NewsOpmlListView>(list => Run(() => _state.StartUnfollow(list))), Handle<NewsOpmlListView>(_state.UnfollowOpmlAsync),
                Handle(() => Run(_state.CancelUnfollow))));
        if (_state.CredentialSubscription is null && CredentialForm() is { } privateFeed)
        {
            yield return PaneControl.For<PrivateFeedCredential, NewsCredentialFormData>("private-feed-credential", PaneRegion.Main,
                privateFeed);
        }
        if (_state.Preview is { } preview)
        {
            yield return PaneControl.For<OpmlPreview, OpmlPreviewData>("opml-preview", PaneRegion.Main,
                new(preview, busy, Handle(_state.ConfirmImportAsync), Handle(() => Run(_state.CancelImport))));
        }
    }

    private IEnumerable<PaneControl> SubscriptionControls(IReadOnlyList<NewsSubscriptionView> feeds)
    {
        foreach (var control in SubscriptionSetupControls(setupOnly: false))
            yield return control;

        var busy = _state.Busy;
        yield return PaneControl.For<FeedList, FeedListData>("feeds", PaneRegion.Main,
            new(feeds, _feed, Handle<NewsSubscriptionView>(feed => Run(() =>
                {
                    _feed = feed.Id;
                    OpenDetail();
                })),
                new("Refresh feeds", Handle(_state.RefreshAsync))
                {
                    Kind = PaneActionKind.Refresh,
                    Disabled = !_state.CanRefresh,
                    Busy = _state.ActiveRefresh is not null,
                }));

        var selected = feeds.FirstOrDefault(feed => feed.Id == _feed);
        yield return PaneControl.For<FeedDetail, FeedDetailData>("feed-detail", PaneRegion.Detail, selected is null
            ? new(null, busy, null, false, false)
            : new(selected, busy, _state.ListTitle(selected), _state.Editing == selected.Id, _state.Removing == selected.Id)
            {
                AccessOpen = _state.ShowAccess(selected),
                FeedCredential = _state.FindCredential(selected.Id, NewsCredentialUse.Feed),
                ArticleCredential = _state.FindCredential(selected.Id, NewsCredentialUse.Article),
                CredentialForm = _state.CredentialSubscription == selected.Id ? CredentialForm() : null,
                OnEdit = Handle(() => Run(() => _state.StartEdit(selected.Id))),
                OnSaveEdit = Handle<FeedEdit>(edit => _state.SaveEditAsync(selected.Id, edit)),
                OnCancelEdit = Handle(() => Run(_state.CancelEdit)),
                OnStartRemoval = Handle(() => Run(() => _state.StartRemoval(selected.Id))),
                OnConfirmRemoval = Handle(() => _state.RemoveAsync(selected.Id)),
                OnCancelRemoval = Handle(() => Run(_state.CancelRemoval)),
                OnStartCredential = Handle<NewsCredentialUse>(use => Run(() => _state.StartCredential(selected, use))),
                OnRevoke = Handle<NewsCredentialView>(_state.RevokeAsync),
                OnConsent = Handle<NewsCredentialView>(_state.SetConsentAsync),
            });
    }

    private IEnumerable<PaneControl> PublisherControls()
    {
        yield return PaneControl.For<PublisherList, PublisherListData>("publishers", PaneRegion.Main,
            new(_state.Publishers, _state.Busy, _state.CanAddPublishers, _state.PublisherFormKey, _state.EditingPublisher,
                _state.RemovingPublisher)
            {
                OnAdd = Handle<NewsPublisherInput>(_state.AddPublisherAsync),
                OnStartEdit = Handle<NewsPublisherView>(publisher => Run(() => _state.StartPublisherEdit(publisher))),
                OnCancelEdit = Handle(() => Run(_state.CancelPublisherEdit)),
                OnSave = Handle<(NewsPublisherView Publisher, NewsPublisherInput Input)>(_state.UpdatePublisherAsync),
                OnStartRemove = Handle<NewsPublisherView>(publisher => Run(() => _state.StartPublisherRemoval(publisher))),
                OnCancelRemove = Handle(() => Run(_state.CancelPublisherRemoval)),
                OnRemove = Handle<NewsPublisherView>(_state.RemovePublisherAsync),
            });
    }

    private NewsCredentialFormData? CredentialForm() => _state.CredentialUse is { } use
        ? new(use, _state.CredentialTarget, _state.CredentialTargetLocked, _state.CredentialScheme, _state.Busy,
            _state.CredentialFormKey, Handle<CredentialSubmission>(_state.SaveCredentialAsync), Handle(() => Run(_state.CloseCredential)))
        : null;

    private Task SelectViewAsync(NewsView view)
    {
        if (_view != view)
            _detailRequested = false;
        _view = view;
        if (view.Kind == NewsViewKind.GroupedDigest)
        {
            // Resolved on open so the digest store is only created when the owner reads the grouped digest.
            _digest ??= new(Services.GetRequiredService<INewsGroupedDigestReader>(),
                Services.GetRequiredService<INewsPreferenceSettings>(), Failures, Logger);
        }
        else
        {
            CloseDigest();
        }
        return UpdateDigestAsync();
    }

    private async Task OpenStoriesAsync()
    {
        _detailRequested = false;
        await SelectViewAsync(NewsView.AllStories);
        if (Navigation is { } navigation)
            await navigation.Navigate.InvokeAsync(Reader);
    }

    private void OpenDetail()
    {
        _detailRequested = true;
        ShowDetail();
    }

    private bool HasSelectedDetail() => _view.Kind switch
    {
        NewsViewKind.Stories => Stories.Any(entry => (entry.SubscriptionId, entry.Key) == _story),
        NewsViewKind.Subscriptions => _state.Feeds?.Any(feed => feed.Id == _feed) == true,
        _ => false,
    };

    private Task UpdateDigestAsync() =>
        _digest is { } digest && _state.Owner is { } owner ? digest.UpdateAsync(owner, _state.LatestDigest) : Task.CompletedTask;

    private void CloseDigest()
    {
        _digest?.Dispose();
        _digest = null;
    }

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    protected override void DisposeControls()
    {
        CloseDigest();
        _state?.Dispose();
    }
}
