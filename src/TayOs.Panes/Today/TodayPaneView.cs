namespace TayOs.Components.Panes.Today;

public sealed class TodayPaneView : PaneView<TodayTab>, IPaneView
{
    public override string Id => "today";
    public override string Title => "Today";
    public override string Icon => "◷";

    public IEnumerable<TodayItem> TodayItems =>
    [
        TodayItem.For<TodayNowNextItem>("today-now-next", TodayItemPlacement.Top),
        TodayItem.For<TodayNeedsYouItem>("today-needs-you", TodayItemPlacement.Primary),
        TodayItem.For<TodayAgendaItem>("today-agenda", TodayItemPlacement.Main)
    ];
}
