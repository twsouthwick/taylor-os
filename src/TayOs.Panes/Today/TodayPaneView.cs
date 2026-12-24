namespace TayOs.Components.Panes.Today;

public sealed class TodayPaneView : ControlPaneView<TodayTab>, IPaneView
{
    public const string PaneId = "today";
    public override string Id => PaneId;
    public override string Title => "Today";
    public override string Icon => "◷";
    public bool IsDefaultRoute => true;
}
