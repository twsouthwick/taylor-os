namespace TayOs.Components.Panes.Settings;

/// <summary>Everything the owner has connected, grouped by the registered <see cref="IConnectionGroup"/>s.</summary>
public sealed class ConnectionsPaneView : ControlPaneView<ConnectionsTab>, IPaneView
{
    public override string Id => ConnectionRoutes.PaneId;
    public override string Title => "Connections";
    public override string Icon => "⇄";
    public PaneGroup Group => PaneGroup.Manage;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => ConnectionRoutes.DetailRoutes;
}
