namespace TayOs.Components.Panes.Tasks;

public sealed class TasksPaneView : ControlPaneView<TasksTab>, IPaneView
{
    public override string Id => "tasks";
    public override string Title => "Tasks";
    public override string Icon => "☑";
}
