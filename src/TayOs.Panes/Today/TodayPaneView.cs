namespace TayOs.Components.Panes.Today;

public sealed class TodayPaneView : ControlPaneView<TodayTab>, IPaneView
{
    public override string Id => "today";
    public override string Title => "Today";
    public override string Icon => "◷";
    public string NavigationAlias => "overview";
}
