using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;

namespace TayOs.Components.Panes.Agents;

public sealed class AgentsPaneView : ControlPaneView<AgentsTab>, IPaneView
{
    public const string PaneId = "agents";
    internal const string ActivitySection = "activity";
    internal const string RunsSection = "runs";
    internal const string SessionsSection = "sessions";
    internal const string MyAgentsSection = "my-agents";
    internal const string BuiltInSection = "built-in";
    internal const string SchedulesSection = "schedules";

    private static readonly PaneRouteParameter RunId = IdParameter("runId");
    private static readonly PaneRouteParameter SessionId = IdParameter("sessionId");
    private static readonly PaneDetailRoute[] RunRoutes =
    [
        new PaneDetailRoute("{runId}", RunId).WithinSection(RunsSection),
        new PaneDetailRoute("{runId}/nodes/{nodeId}", RunId, PaneRouteParameter.Create<int>("nodeId",
            (string segment, out int id) => int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                && id > 0 && segment == id.ToString(CultureInfo.InvariantCulture),
            (destination, id) => destination with { SubItemId = id.ToString(CultureInfo.InvariantCulture) },
            destination => destination.SubItemId)).WithinSection(RunsSection)
    ];

    public AgentsPaneView() : this([])
    {
    }

    [ActivatorUtilitiesConstructor]
    public AgentsPaneView(IEnumerable<ISettingsSection> sections) =>
        Visibility = new(RunsRequirement(sections).Or(UserFeatureRequirement.Any<OwnerCopilotSessions>(
            static (user, ct) => user.ReadPresenceAsync<OwnerCopilotSessions>(ct))));

    public override string Id => PaneId;
    public override string Title => "Agents";
    public override string Icon => "↻";
    public PaneGroup Group => PaneGroup.Manage;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } =
    [
        PaneDetailRoute.ForSection(ActivitySection),
        .. RunRoutes,
        PaneDetailRoute.ForSection(RunsSection),
        PaneDetailRoute.ForSection(SessionsSection),
        new PaneDetailRoute("{sessionId}", SessionId).WithinSection(SessionsSection),
        PaneDetailRoute.ForSection(MyAgentsSection),
        PaneDetailRoute.ForSection(BuiltInSection).WithinSection(MyAgentsSection),
        PaneDetailRoute.ForSection(SchedulesSection),
    ];
    public IReadOnlyList<PaneRouteAlias> RouteAliases { get; } =
    [
        new("agent-runs", RunsSection, RunRoutes),
        new("copilot-sessions", SessionsSection, [new("{sessionId}", SessionId)]),
    ];
    public PaneVisibility Visibility { get; }

    public static PaneDestination Run(Guid id) => new(PaneId, RunsSection, ItemId: id.ToString("D"));

    public static PaneDestination Session(Guid id) => new(PaneId, SessionsSection, ItemId: id.ToString("D"));

    public static PaneDestination RunNode(Guid id, int node) => node == 0 ? Run(id)
        : Run(id) with { SubItemId = node.ToString(CultureInfo.InvariantCulture) };

    // Existing agent work keeps the pane, and a configured source lets the owner start a first agent from it.
    internal static UserFeatureRequirement RunsRequirement(IEnumerable<ISettingsSection> sections)
    {
        var work = UserFeatureRequirement.Any<OwnerAgentWork>(static (user, ct) => user.ReadPresenceAsync<OwnerAgentWork>(ct));
        return UserFeatureRequirement.Any<IUserAgents>()
            .And(SettingsSections.AnyConfigured(sections) is { } configured ? work.Or(configured) : work);
    }

    private static PaneRouteParameter IdParameter(string name) => PaneRouteParameter.Create<Guid>(name,
        (string segment, out Guid id) => Guid.TryParseExact(segment, "D", out id),
        (destination, id) => destination with { ItemId = id.ToString("D") },
        destination => destination.ItemId);
}
