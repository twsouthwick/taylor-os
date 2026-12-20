namespace TayOs.Components.Panes.Workstreams;

public sealed class TasksPaneView : PaneView<TasksTab>, IPaneView
{
    public override string Id => "workstreams";
    public override string Title => "Queue";
    public override string Icon => "✓";
    public string SettingsSection => Title;
}
