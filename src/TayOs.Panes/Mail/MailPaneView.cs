namespace TayOs.Components.Panes.Mail;

public sealed class MailPaneView : ControlPaneView<MailTab>, IPaneView
{
    public override string Id => "mail";
    public override string Title => "Mail";
    public override string Icon => "✉";

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<InboxDigestCard>("inbox-digest", PaneRegion.Side)];
}