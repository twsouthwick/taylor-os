using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components.Panes.AgentRuns;

public sealed class AgentRunsPaneView : ControlPaneView<AgentRunsTab>, IPaneView
{
    public const string PaneId = "agent-runs";
    private static readonly PaneDetailRoute[] Routes =
    [
        new("runs/{runId}", PaneRouteParameter.Create<Guid>("runId",
            (string segment, out Guid id) => Guid.TryParseExact(segment, "D", out id),
            (destination, id) => destination with { ItemId = id.ToString("D") },
            destination => destination.ItemId))
    ];

    public override string Id => PaneId;
    public override string Title => "Agent runs";
    public override string Icon => "↻";
    public PaneGroup Group => PaneGroup.Manage;
    public string TabGroup => PaneTabGroups.AgentActivity;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;

    public static PaneDestination Run(Guid id) => new(PaneId, ItemId: id.ToString("D"));

    public static bool ShouldRegister(IServiceCollection services) =>
        services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(IAgentRunHistory));
}
