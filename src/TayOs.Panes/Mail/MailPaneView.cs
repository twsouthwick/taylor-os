namespace TayOs.Components.Panes.Mail;

public sealed class MailPaneView : PaneView<MailTab>, IPaneView
{
    public override string Id => "mail";
    public override string Title => "Mail";
    public override string Icon => "✉";

    public IEnumerable<TodayItem> TodayItems => [TodayItem.For<InboxBriefingCard>("inbox-briefing", TodayItemPlacement.Main)];
}