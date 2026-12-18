namespace TayOs.Components.Panes.Workstreams;

public sealed class TasksPaneView : PaneView<TasksTab>, IPaneView
{
    public override string Id => "workstreams";
    public override string Title => "Workstreams";
    public override string Icon => "✓";
}
