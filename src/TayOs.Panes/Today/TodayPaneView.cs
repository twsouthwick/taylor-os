namespace TayOs.Components.Panes.Today;

public sealed class TodayPaneView : PaneView<TodayTab>, IPaneView
{
    public override string Id => "today";
    public override string Title => "Today";
    public override string Icon => "◷";

    public IEnumerable<TodayItem> TodayItems =>
    [
        TodayItem.For<TodayAgendaItem>("today-agenda", TodayItemPlacement.Main),
        TodayItem.For<TodayNeedsYouItem>("today-needs-you"),
        TodayItem.For<TodayActiveJobsItem>("today-active-jobs")
    ];
}
