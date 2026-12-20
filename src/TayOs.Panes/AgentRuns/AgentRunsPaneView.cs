namespace TayOs.Components.Panes.AgentRuns;

public sealed class AgentRunsPaneView : ControlPaneView<AgentRunsTab>, IPaneView
{
    public override string Id => "agent-runs";
    public override string Title => "Agent runs";
    public override string Icon => "↻";
    public string SettingsSection => DashboardSettings.AgentActivity;
}
