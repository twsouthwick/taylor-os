namespace TayOs.Components.Panes.Overview;

internal sealed class OverviewPaneView : PaneView<OverviewTab>, IPaneView
{
    public override string Id => "overview";
    public override string Title => "Overview";
    public override string Icon => "◈";
}
