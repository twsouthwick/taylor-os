namespace TayOs.Components.Panes.Workstreams;

internal sealed class TasksPaneView : PaneView<TasksTab>, IPaneView
{
    public override string Id => "workstreams";
    public override string Title => "Workstreams";
    public override string Icon => "✓";
}
