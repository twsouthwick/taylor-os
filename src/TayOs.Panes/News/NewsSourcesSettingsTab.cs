using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

public sealed class NewsSourcesSettingsTab : ControlPane
{
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<NewsSourcesSettingsTab> Logger { get; set; } = default!;

    private NewsSourcesSettingsState? _state;
    private Guid? _feed;

    protected override string DetailBackLabel => "Back to subscriptions";

    protected override async Task OnInitializedAsync()
    {
        if (User is not { } user)
            return;
        var news = user.News;
        _state = new(news.Subscriptions, news.CredentialSettings, news.Publishers, user.Features.Get<IAgentOrchestratorService>(),
            Failures, Logger, news.SourceHelpers,
            (id, confirmation) => FinishConnectionAddAsync(NewsSourcesSection.SectionId, id?.ToString("D"), confirmation));
        Watch([ChangeTopic.News, ChangeTopic.FeedSources, IUserProviders.Changed, IIntegrationProviderFeatures.Changed], _state.ReloadChangedAsync);
        await _state.InitializeAsync(user.Id, Context.WorkItems);
    }

    protected override Task OnParametersSetAsync()
    {
        if (ConnectionDetailSelection is { Kind: ConnectionDetailKind.Row, ItemId: { } itemId })
            _feed = Guid.TryParseExact(itemId, "D", out var id) ? id : null;
        return _state?.SyncJobsAsync(Context.WorkItems) ?? Task.CompletedTask;
    }

    protected override IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection) =>
        DescribeControls().Where(control => control.Id is "news-notices" or "news-source-saved" or "loading" or "load-failed"
            || selection.Kind switch
            {
                ConnectionDetailKind.Row => control.Id == "feed-detail",
                ConnectionDetailKind.Group => control.Id.StartsWith("opml-lists-", StringComparison.Ordinal) || control.Id == "publishers",
                ConnectionDetailKind.Add => control.Id is "subscription-tools" or "private-feed-credential" or "opml-preview"
                    || control.Id.StartsWith("source-helpers-", StringComparison.Ordinal),
                _ => false,
            });

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_state is null)
        {
            yield return PaneControl.For<NewsNotices, NewsNoticesData>("news-notices", PaneRegion.CommandInfo,
                new(null, "Sign in to manage subscriptions.", null, null));
            yield break;
        }
        var notices = new NewsNoticesData(_state.SetupResult is null ? _state.Status : null, _state.Error,
            _state.ActiveRefresh, _state.LatestRefresh);
        yield return PaneControl.For<NewsNotices, NewsNoticesData>("news-notices", PaneRegion.CommandInfo, notices) with
        {
            Visible = notices is not { Status: null, Error: null, ActiveRefresh: null, LatestRefresh: null },
        };
        if (_state.Owner is null)
            yield break;

        if (_state.SetupResult is { } result)
            yield return new PaneStateControl("news-source-saved", PaneRegion.Top, PaneStateKind.Notice, result,
                new("Read News", default) { Href = "./" + NewsPaneView.PaneId, SameTab = true });

        if (_state.Feeds is not { } feeds)
        {
            yield return _state.Busy
                ? new PaneStateControl("loading", PaneRegion.Main, PaneStateKind.Loading, "Loading subscriptions…")
                : new PaneStateControl("load-failed", PaneRegion.Main, PaneStateKind.Error, "Subscriptions couldn't be loaded.",
                    new("Retry loading subscriptions", Handle(_state.RetryLoadAsync)));
            yield break;
        }

        var busy = _state.Busy;
        yield return PaneControl.For<SubscriptionTools, SubscriptionToolsData>("subscription-tools", PaneRegion.Main,
            new(busy, _state.Preview is not null, _state.AddFormKey, _state.FileInputKey, Handle<string>(_state.AddAsync),
                Handle(() => Run(() => _state.StartCredential(null, NewsCredentialUse.Feed))),
                Handle<InputFileChangeEventArgs>(_state.PreviewAsync)));
        if (_state.SourceHelpers.Count != 0)
        {
            // Re-keying the control clears the typed input after a successful follow.
            yield return PaneControl.For<SourceHelpers, SourceHelpersData>($"source-helpers-{_state.HelperFormKey}", PaneRegion.Main,
                new(_state.SourceHelpers, _state.SelectedHelper ?? _state.SourceHelpers[0].Id, busy, _state.HelperCandidates,
                    _state.HelperPreview)
                {
                    OnSelect = Handle<string>(id => Run(() => _state.SelectHelper(id))),
                    OnResolve = Handle<string>(_state.ResolveHelperAsync),
                    OnPreview = Handle<NewsSourceCandidateView>(_state.PreviewHelperCandidateAsync),
                    OnFollow = Handle(_state.FollowHelperPreviewAsync),
                    OnCancelPreview = Handle(() => Run(_state.CancelHelperPreview)),
                });
        }
        // Re-keying the control clears the list URL after a successful follow.
        yield return PaneControl.For<OpmlLists, OpmlListsData>($"opml-lists-{_state.OpmlFormKey}", PaneRegion.Main,
            new(_state.OpmlLists, busy, _state.Unfollowing, Handle<string>(_state.FollowOpmlAsync),
                Handle<NewsOpmlListView>(list => Run(() => _state.StartUnfollow(list))), Handle<NewsOpmlListView>(_state.UnfollowOpmlAsync),
                Handle(() => Run(_state.CancelUnfollow))) { OnResume = Handle<NewsOpmlListView>(_state.ResumeOpmlAsync) });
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
        yield return PaneControl.For<FeedList, FeedListData>("feeds", PaneRegion.Main,
            new(feeds, _feed, Handle<NewsSubscriptionView>(feed => Run(() =>
                {
                    _feed = feed.Id;
                    ShowDetail();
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
                OnResume = Handle(() => _state.SaveEditAsync(selected.Id,
                    new(selected.Version, selected.Title, selected.Group, false))),
                OnSaveEdit = Handle<FeedEdit>(edit => _state.SaveEditAsync(selected.Id, edit)),
                OnCancelEdit = Handle(() => Run(_state.CancelEdit)),
                OnStartRemoval = Handle(() => Run(() => _state.StartRemoval(selected.Id))),
                OnConfirmRemoval = Handle(() => _state.RemoveAsync(selected.Id)),
                OnCancelRemoval = Handle(() => Run(_state.CancelRemoval)),
                OnStartCredential = Handle<NewsCredentialUse>(use => Run(() => _state.StartCredential(selected, use))),
                OnRevoke = Handle<NewsCredentialView>(_state.RevokeAsync),
                OnConsent = Handle<NewsCredentialView>(_state.SetConsentAsync),
            });

        if (_state.Publishers.Count > 0 || _state.CanAddPublishers)
        {
            yield return PaneControl.For<PublisherList, PublisherListData>("publishers", PaneRegion.Main,
                new(_state.Publishers, busy, _state.CanAddPublishers, _state.PublisherFormKey, _state.EditingPublisher,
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
    }

    private NewsCredentialFormData? CredentialForm() => _state is { CredentialUse: { } use } state
        ? new(use, state.CredentialTarget, state.CredentialTargetLocked, state.CredentialScheme, state.Busy,
            state.CredentialFormKey, Handle<CredentialSubmission>(state.SaveCredentialAsync), Handle(() => Run(state.CloseCredential)))
        : null;

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    protected override void DisposeControls() => _state?.Dispose();
}
