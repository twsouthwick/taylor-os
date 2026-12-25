using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;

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

    public AgentRunsPaneView() : this([])
    {
    }

    // Existing agent work keeps the pane, and a configured source lets the owner start a first agent from it.
    [ActivatorUtilitiesConstructor]
    public AgentRunsPaneView(IEnumerable<ISettingsSection> sections)
    {
        Visibility = SettingsSections.AnyConfigured(sections) is { } configured
            ? new(UserFeatureRequirement.Any<OwnerAgentWork>(static (user, ct) => user.ReadPresenceAsync<OwnerAgentWork>(ct))
                .Or(configured))
            : PaneVisibility.Always;
    }

    public override string Id => PaneId;
    public override string Title => "Agent runs";
    public override string Icon => "↻";
    public PaneGroup Group => PaneGroup.Manage;
    public string TabGroup => PaneTabGroups.AgentActivity;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
    public PaneVisibility Visibility { get; }

    public static PaneDestination Run(Guid id) => new(PaneId, ItemId: id.ToString("D"));
}
