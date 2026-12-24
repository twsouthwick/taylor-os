using TayOs.Accounts;

namespace TayOs.Components.Panes.Tasks;

public sealed class TasksPaneView : ControlPaneView<TasksTab>, IPaneView
{
    public const string PaneId = "tasks";

    public override string Id => PaneId;
    public override string Title => "Tasks";
    public override string Icon => "☑";
    public AccountSetupIntent AccountSetup => new(ConnectedAccountAccess.TasksRead,
        "Read-only Tasks access lets Taylor OS show your lists and due dates without changing tasks.", "Open Tasks");

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<TasksTodayCard>("tasks-today", PaneRegion.Side)];
}
