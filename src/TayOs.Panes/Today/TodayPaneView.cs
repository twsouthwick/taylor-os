namespace TayOs.Components.Panes.Today;

public sealed class TodayPaneView(TodayPaneFeatures features) : PaneView<TodayTab>, IPaneView
{
    public override string Id => "today";
    public override string Title => "Today";
    public override string Icon => "◷";

    public IEnumerable<TodayItem> TodayItems
    {
        get
        {
            if (features.Calendar)
                yield return TodayItem.For<TodayNowNextItem>("today-now-next", TodayItemPlacement.Top);
            if (features.Mail)
                yield return TodayItem.For<TodayNeedsYouItem>("today-needs-you", TodayItemPlacement.Primary);
            if (features.Calendar)
                yield return TodayItem.For<TodayAgendaItem>("today-agenda", TodayItemPlacement.Main);
            yield return TodayItem.For<AttentionList>("today-job-attention");
            yield return TodayItem.For<RecommendationList>("today-recommendations");
        }
    }
}
