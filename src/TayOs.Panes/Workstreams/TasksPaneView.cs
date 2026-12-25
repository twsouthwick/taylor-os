using TayOs.Services;

namespace TayOs.Components.Panes.Workstreams;

public sealed class TasksPaneView : ControlPaneView<TasksTab>, IPaneView
{
    public const string PaneId = "workstreams";
    private static readonly PaneDetailRoute[] Routes =
    [
        new("jobs/{jobId}", PaneRouteParameter.Create<Guid>("jobId",
            (string segment, out Guid id) => Guid.TryParseExact(segment, "D", out id),
            (destination, id) => destination with { ItemId = id.ToString("D") },
            destination => destination.ItemId))
    ];

    public override string Id => PaneId;
    public override string Title => "Queue";
    public override string Icon => "✓";
    public PaneGroup Group => PaneGroup.Manage;
    public string RouteSegment => "queue";
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
    public bool ShowsWorkQueue => true;
    public PaneVisibility Visibility { get; } =
        PaneVisibility.WhenUserHas<OwnerJobs>(static (user, ct) => user.ReadPresenceAsync<OwnerJobs>(ct));
}
