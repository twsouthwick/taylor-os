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
    protected override string HomePageId => CustomPagePaneView.PaneId;

    // A page made from a template that has no renderer of its own starts with the template's layout.
    protected override PageLayout DefaultLayout => Page is { TemplateId: { } templateId } && User is { } user
        && user.Features.Get<IUserPages>()?.Templates.FirstOrDefault(template => template.Id == templateId) is { Layout: { } layout }
        ? layout : PageLayout.Empty;

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (Page is not { } page)
        {
            yield return !PageLoaded
                ? new PaneStateControl("custom-page-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading the page…")
                : PageUnavailable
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

        if (PageUnavailable)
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
        yield return RenderPageLayout(layout, blocks, PageStyle, hidden: empty);
    }

    private Task DismissZoneNoticeAsync()
    {
        State.DismissZoneNotice();
        return Task.CompletedTask;
    }
}
