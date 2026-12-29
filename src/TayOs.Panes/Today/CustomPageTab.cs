using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Layout;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// One of the owner's saved pages, rendered and edited through the shared layout renderer with the page's style. A page
/// with nothing available shows an empty state that opens the editor instead of hiding.
/// </summary>
public sealed class CustomPageTab : TodayPagePane
{
    [Inject] private ILogger<CustomPageTab> Logger { get; set; } = default!;

    private ITayOsUser? _user;
    private Guid? _owner;
    private CustomPage? _page;
    private bool _pageLoaded;
    private bool _pageUnavailable;
    private int _pageRead;

    // The shell keys this pane by page, so the routed page is fixed for the controller's lifetime.
    private string? RoutedPageId => Navigation?.Current is { PaneId: CustomPagePaneView.PaneId, ItemId: var id }
        && PageLayout.IsValidPageId(id) ? id : null;

    protected override string PageId => RoutedPageId ?? CustomPagePaneView.PaneId;
    protected override PageLayout DefaultLayout => PageLayout.Empty;
    protected override string DisplayTitle => _page?.Title ?? Title;

    protected override Task OnParametersSetAsync()
    {
        if (RoutedPageId is null)
        {
            _pageLoaded = true;
            return Task.CompletedTask;
        }

        var user = User;
        var owner = Context.OwnerId;
        if (ReferenceEquals(user, _user) && owner == _owner)
            return base.OnParametersSetAsync();

        _user = user;
        _owner = owner;
        _page = null;
        _pageLoaded = false;
        _pageUnavailable = false;
        if (user is null || owner is not { } currentOwner || currentOwner != user.Id)
        {
            _pageLoaded = true;
            return base.OnParametersSetAsync();
        }

        Watch(IUserPages.Changed, () => ReloadPageAsync(user, currentOwner));
        return Task.WhenAll(ReloadPageAsync(user, currentOwner), base.OnParametersSetAsync());
    }

    private bool IsCurrent(ITayOsUser user, Guid owner) =>
        !Lifetime.IsCancellationRequested && ReferenceEquals(User, user) && user.Id == owner && Context.OwnerId == owner;

    private async Task ReloadPageAsync(ITayOsUser user, Guid owner)
    {
        if (!IsCurrent(user, owner) || RoutedPageId is not { } pageId)
            return;
        var version = ++_pageRead;
        var page = _page;
        var unavailable = false;
        try
        {
            page = await user.Pages.GetAsync(pageId, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not read custom page {PageId} ({FailureType}).", pageId, ex.GetType().Name);
            unavailable = true;
        }

        if (version != _pageRead || !IsCurrent(user, owner))
            return;
        _page = page;
        _pageUnavailable = unavailable;
        _pageLoaded = true;
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_page is not { } page)
        {
            yield return !_pageLoaded
                ? new PaneStateControl("custom-page-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading the page…")
                : _pageUnavailable
                    ? new PaneStateControl("custom-page-unavailable", PaneRegion.Main, PaneStateKind.Error,
                        "This page couldn't be loaded.", new("Try again", Handle(RetryPageAsync)))
                    : new PaneStateControl("custom-page-missing", PaneRegion.Main, PaneStateKind.Empty,
                        "This page doesn't exist. It may have been deleted.");
            yield break;
        }

        var work = Context.WorkItems;
        var blocks = DescribeBlocks(work, TodayJobSummary.From(work)).ToDictionary(control => control.Id, StringComparer.Ordinal);
        foreach (var control in DescribeLayoutEditing(blocks))
            yield return control;

        if (_pageUnavailable)
            yield return new PaneStateControl("custom-page-stale", PaneRegion.Top, PaneStateKind.Notice,
                "The page couldn't be refreshed. Showing the last loaded version.", new("Try again", Handle(RetryPageAsync)));
        if (State.ZoneNotice is { } zoneNotice)
            yield return new PaneStateControl("time-zone", PaneRegion.Top, PaneStateKind.Notice, zoneNotice, new("Dismiss", Handle(DismissZoneNoticeAsync)));
        if (State.Notice is { } notice)
            yield return new PaneTextControl("today-notice", PaneRegion.Top, notice, "today-notice", Announce: true);
        if (PageLayoutNotice is { } layoutNotice)
            yield return layoutNotice;
        if (DescribeRecovery(work) is { } recovery)
            yield return recovery;
        if (IsEditingLayout)
            yield break;

        var layout = SavedLayout ?? DefaultLayout;
        var empty = ShowsNoBlocks(layout, blocks);
        if (empty)
            yield return new PaneStateControl("custom-page-empty", PaneRegion.Main, PaneStateKind.Empty,
                layout.BlockIds.Any() ? "Nothing on this page is available right now. Edit the page to change its blocks."
                    : "This page is empty. Edit the page to add blocks.",
                EditLayoutAction);

        // An empty page keeps its blocks mounted, so one that becomes available again replaces the empty state.
        yield return RenderPageLayout(layout, blocks, PageLayoutStyles.Find(page.LayoutStyleId) ?? PageLayoutStyles.Default,
            hidden: empty);
    }

    private Task RetryPageAsync() =>
        _user is { } user && _owner is { } owner ? ReloadPageAsync(user, owner) : Task.CompletedTask;

    private Task DismissZoneNoticeAsync()
    {
        State.DismissZoneNotice();
        return Task.CompletedTask;
    }
}
