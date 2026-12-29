using TayOs.Components.Panes.Layout;
using TayOs.Pages;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// Places the owner's Newspaper layout through the shared renderer and editor. It defaults to the current Today Paper
/// edition, and any Today block can be added beside it.
/// </summary>
public sealed class NewspaperTab : TodayPagePane
{
    private static readonly PageLayout Default = new([new PageRow([new PageColumn([TodayBlockInfo.Edition])])]);

    protected override string? Badge => State.Today?.ToString("ddd, MMM d");
    protected override string HomePageId => NewspaperPaneView.PaneId;
    protected override PageLayout DefaultLayout => Default;

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (DescribeDeletedPage() is { } deleted)
        {
            yield return deleted;
            yield break;
        }

        // The editorial stylesheet belongs to the Newspaper style; a page restyled to another style drops it.
        if (PageStyle is null || PageStyle.Id == NewspaperPaneView.PageTemplate.LayoutStyleId)
            yield return PaneControl.For<NewspaperStyle>("newspaper-style", PaneRegion.Main) with { Order = -1 };

        var work = Context.WorkItems;
        var blocks = DescribeBlocks(work, TodayJobSummary.From(work)).ToDictionary(control => control.Id, StringComparer.Ordinal);
        foreach (var control in DescribeLayoutEditing(blocks))
            yield return control;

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

        yield return RenderPageLayout(SavedLayout ?? DefaultLayout, blocks, PageStyle);
    }

    private Task DismissZoneNoticeAsync()
    {
        State.DismissZoneNotice();
        return Task.CompletedTask;
    }
}
