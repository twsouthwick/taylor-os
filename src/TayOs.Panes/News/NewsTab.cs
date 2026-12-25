using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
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
    [Inject] private INewsDigestRuns DigestRuns { get; set; } = default!;
    [Inject] private IServiceProvider Services { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<NewsTab> Logger { get; set; } = default!;

    private Guid? _owner;
    private IReadOnlyList<NewsSubscriptionView>? _feeds;
    private IReadOnlyList<NewsDigestEntry>? _stories;
    private IReadOnlyList<NewsCredentialView> _access = [];
    private NewsView _view = NewsView.AllStories;
    private (Guid Feed, string Key)? _story;
    private bool _loading, _startingDigest;
    private string? _status, _loadError, _digestError;
    private string? _refreshFingerprint;

    // Created when the grouped digest opens and disposed when it closes, so each visit reloads the saved digest.
    private GroupedNewsDigestState? _digest;
    private int _preferenceFormKey;

    private IEnumerable<WorkItemProgress> RefreshJobs => Context.WorkItems.Where(job => job.Kind == NewsJobKinds.RefreshNews);
    private WorkItemProgress? ActiveRefresh => RefreshJobs.FirstOrDefault(job => !job.IsTerminal);
    private WorkItemProgress? LatestDigest => Context.WorkItems.Where(job => job.Kind == NewsJobKinds.DigestNews)
        .MaxBy(job => job.UpdatedAt);

    protected override string? Badge => _stories is { Count: > 0 } stories ? $"{stories.Count} stories" : null;

    protected override string? RailSummary => _owner is null ? null : _view.Kind == NewsViewKind.GroupedDigest
        ? "Grouped digest"
        : _view.Feed is { } feed ? _feeds?.FirstOrDefault(item => item.Id == feed)?.Title ?? "Stories" : "All stories";

    protected override string DetailBackLabel => "Back to stories";

    protected override async Task OnInitializedAsync()
    {
        _owner = OwnerIdentity.GetOwnerId((await AuthenticationStateTask).User);
        if (_owner is null)
        {
            _loadError = "Sign in to read News.";
            return;
        }

        Watch([ChangeTopic.News, ChangeTopic.FeedSources, IUserProviders.Changed, IIntegrationProviderFeatures.Changed], ReloadAsync);
        await ReloadAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_stories is not null && ActiveRefresh is null && _refreshFingerprint != RefreshFingerprint())
            await ReloadAsync();
        await UpdateDigestAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var refresh = _owner is not null && _view.Kind == NewsViewKind.Stories;
        var notices = new NewsNoticesData(_status, _loadError ?? _digestError,
            refresh ? ActiveRefresh : null,
            refresh ? RefreshJobs.MaxBy(job => job.UpdatedAt) : null);
        yield return PaneControl.For<NewsNotices, NewsNoticesData>("news-notices", PaneRegion.Top, notices) with
        {
            Visible = notices is not { Status: null, Error: null, ActiveRefresh: null, LatestRefresh: null },
        };
        if (_owner is not Guid owner)
            yield break;

        yield return new PaneButtonControl("news-sources", PaneRegion.CommandActions,
            new("Manage news sources", default) { Href = NewsSourcesSection.Href, SameTab = true });
        yield return PaneControl.For<NewsRail, NewsRailData>("news-views", PaneRegion.Rail,
            new(_feeds ?? [], _stories ?? [], _view, Handle<NewsView>(SelectViewAsync)));

        if (_view.Kind == NewsViewKind.GroupedDigest)
        {
            if (_digest is { } digest)
            {
                yield return PaneControl.For<GroupedNewsDigestView, GroupedNewsDigestData>("grouped-digest", PaneRegion.Main,
                    new(owner, digest, LatestDigest, _loading || _startingDigest, _preferenceFormKey, Handle(RefreshDigestAsync),
                        Handle(digest.ReloadAsync),
                        Handle<NewsPreferenceChange>(change => digest.ChangeAsync(change, () => _preferenceFormKey++)),
                        Handle(digest.ResetAsync)));
            }
            yield break;
        }

        if (_stories is null)
        {
            yield return _loadError is null
                ? new PaneStateControl("loading-stories", PaneRegion.Main, PaneStateKind.Loading, "Loading stories…")
                : new PaneStateControl("load-failed", PaneRegion.Main, PaneStateKind.Error, "Stories couldn't be loaded.",
                    new("Retry loading stories", Handle(ReloadAsync)));
            yield break;
        }

        var stories = _stories.Where(entry => _view.Feed is not { } feed || entry.SubscriptionId == feed).ToArray();
        yield return stories.Length > 0
            ? PaneControl.For<StoryList, StoryListData>("stories", PaneRegion.Main, new(stories, _story,
                Handle<NewsDigestEntry>(entry =>
                {
                    _story = (entry.SubscriptionId, entry.Key);
                    ShowDetail();
                    return Task.CompletedTask;
                })))
            : new PaneStateControl("no-stories", PaneRegion.Main, PaneStateKind.Empty,
                "No saved news entries yet. Open News sources in Settings to check refresh status or refresh your feeds.");
        var selected = stories.FirstOrDefault(entry => (entry.SubscriptionId, entry.Key) == _story);
        yield return PaneControl.For<StoryDetail, StoryDetailData>("story-detail", PaneRegion.Detail,
            new(selected, selected is not null && AllowsArticleText(selected)));
    }

    private async Task ReloadAsync()
    {
        if (_loading || _owner is null)
            return;
        _loading = true;
        _loadError = null;
        try
        {
            var fingerprint = RefreshFingerprint();
            _feeds = await Subscriptions.ListAsync(Lifetime);
            _access = await Credentials.ListAsync(Lifetime);
            _stories = await Subscriptions.ReadDigestAsync(Lifetime);
            _refreshFingerprint = fingerprint;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning(ex, "Unable to access saved News stories");
            _loadError = "Unable to access saved news. Try again.";
        }
        finally
        {
            _loading = false;
        }
    }

    private string RefreshFingerprint() =>
        string.Join("|", RefreshJobs.Select(job => $"{job.Id}:{job.UpdatedAt.UtcTicks}"));

    private bool AllowsArticleText(NewsDigestEntry entry) => _access.FirstOrDefault(access =>
        access.SubscriptionId == entry.SubscriptionId && access.Use == NewsCredentialUse.Article) is
        { Status: NewsCredentialStatus.Connected, AllowRemoteArticleText: true } access
        && access.Origin == entry.ArticleCredentialOrigin;

    private async Task RefreshDigestAsync()
    {
        if (_startingDigest)
            return;
        _startingDigest = true;
        _status = _digestError = null;
        try
        {
            var start = await DigestRuns.StartAsync(Lifetime);
            if (start.Job is { } job)
                _status = job.IsTerminal ? job.Message : "Digest requested. See Agent runs for details.";
            else
                _digestError = start.Error;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning(ex, "Unable to queue the News digest");
            _digestError = "Unable to queue the News digest. Try again.";
        }
        finally
        {
            _startingDigest = false;
        }
    }

    private Task SelectViewAsync(NewsView view)
    {
        if (_view != view)
            CloseDetail();
        _view = view;
        if (view.Kind == NewsViewKind.GroupedDigest)
        {
            // Resolve only when the owner opens the grouped digest.
            _digest ??= new(Services.GetRequiredService<INewsGroupedDigestReader>(),
                Services.GetRequiredService<INewsPreferenceSettings>(), Failures, Logger);
        }
        else
        {
            _digest?.Dispose();
            _digest = null;
        }
        return UpdateDigestAsync();
    }

    private Task UpdateDigestAsync() =>
        _digest is { } digest && _owner is { } owner ? digest.UpdateAsync(owner, LatestDigest) : Task.CompletedTask;

    protected override void DisposeControls() => _digest?.Dispose();
}
