using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components.Panes.AgentRuns;

public sealed class AgentRunsPaneView : ControlPaneView<AgentRunsTab>, IPaneView
{
    public override string Id => "agent-runs";
    public override string Title => "Agent runs";
    public override string Icon => "↻";
    public PaneGroup Group => PaneGroup.Manage;
    public string TabGroup => PaneTabGroups.AgentActivity;

    public static bool ShouldRegister(IServiceCollection services) =>
        services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(IAgentRunHistory));
}
