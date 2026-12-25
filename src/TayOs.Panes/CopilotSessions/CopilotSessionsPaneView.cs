using TayOs.Services;

namespace TayOs.Components.Panes.CopilotSessions;

public sealed class CopilotSessionsPaneView : ControlPaneView<CopilotSessionsTab>, IPaneView
{
    public const string PaneId = "copilot-sessions";

    public override string Id => PaneId;
    public override string Title => "Copilot sessions";
    public override string Icon => "◎";
    public PaneGroup Group => PaneGroup.Manage;
    public string TabGroup => PaneTabGroups.AgentActivity;
    public PaneVisibility Visibility { get; } = PaneVisibility.WhenUserHas<OwnerCopilotSessions>(
        static (user, ct) => user.ReadPresenceAsync<OwnerCopilotSessions>(ct));
}
