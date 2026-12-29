using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;

namespace TayOs.Components.Panes.AgentRuns;

public sealed class AgentRunsPaneView : ControlPaneView<AgentRunsTab>, IPaneView
{
    public const string PaneId = "agent-runs";
    private static readonly PaneRouteParameter RunId = PaneRouteParameter.Create<Guid>("runId",
        (string segment, out Guid id) => Guid.TryParseExact(segment, "D", out id),
        (destination, id) => destination with { ItemId = id.ToString("D") },
        destination => destination.ItemId);
    private static readonly PaneDetailRoute[] Routes =
    [
        new("runs/{runId}", RunId),
        new("runs/{runId}/nodes/{nodeId}", RunId, PaneRouteParameter.Create<int>("nodeId",
            (string segment, out int id) => int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                && id > 0 && segment == id.ToString(CultureInfo.InvariantCulture),
            (destination, id) => destination with { SubItemId = id.ToString(CultureInfo.InvariantCulture) },
            destination => destination.SubItemId))
    ];

    public AgentRunsPaneView() : this([])
    {
    }

    // Existing agent work keeps the pane, and a configured source lets the owner start a first agent from it.
    [ActivatorUtilitiesConstructor]
    public AgentRunsPaneView(IEnumerable<ISettingsSection> sections)
    {
        var work = UserFeatureRequirement.Any<OwnerAgentWork>(static (user, ct) => user.ReadPresenceAsync<OwnerAgentWork>(ct));
        Visibility = new(SettingsSections.AnyConfigured(sections) is { } configured ? work.Or(configured) : work);
    }

    public override string Id => PaneId;
    public override string Title => "Agent runs";
    public override string Icon => "↻";
    public PaneGroup Group => PaneGroup.Manage;
    public string TabGroup => PaneTabGroups.AgentActivity;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
    public PaneVisibility Visibility { get; }

    public static PaneDestination Run(Guid id) => new(PaneId, ItemId: id.ToString("D"));

    public static PaneDestination RunNode(Guid id, int node) => node == 0 ? Run(id)
        : Run(id) with { SubItemId = node.ToString(CultureInfo.InvariantCulture) };
}
