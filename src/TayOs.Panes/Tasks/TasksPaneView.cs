namespace TayOs.Components.Panes.Tasks;

public sealed class TasksPaneView : ControlPaneView<TasksTab>, IPaneView
{
    public const string PaneId = "tasks";

    public override string Id => PaneId;
    public override string Title => "Tasks";
    public override string Icon => "☑";

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<TasksTodayCard>("tasks-today", PaneRegion.Side)];
}
