namespace TayOs.Components.Panes.Settings;

/// <summary>Everything the owner has connected, grouped by the registered <see cref="IConnectionGroup"/>s.</summary>
public sealed class ConnectionsPaneView : ControlPaneView<ConnectionsTab>, IPaneView
{
    public const string PaneId = ConnectionRoutes.PaneId;

    public override string Id => PaneId;
    public override string Title => "Connections";
    public override string Icon => "⇄";
    public PaneGroup Group => PaneGroup.Manage;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => ConnectionRoutes.DetailRoutes;

    // Connections used to be a Settings section; its old links still open here.
    public IReadOnlyList<PaneRouteAlias> RouteAliases { get; } = [new("settings/connections", DetailRoutes: ConnectionRoutes.DetailRoutes)];
}
