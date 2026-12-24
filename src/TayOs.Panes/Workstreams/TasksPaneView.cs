namespace TayOs.Components.Panes.Workstreams;

public sealed class TasksPaneView : ControlPaneView<TasksTab>, IPaneView
{
    public override string Id => "workstreams";
    public override string Title => "Queue";
    public override string Icon => "✓";
    public PaneGroup Group => PaneGroup.Manage;
    public string NavigationAlias => "queue";
    public string LinkId => NavigationAlias;
    public bool ShowsWorkQueue => true;
}
