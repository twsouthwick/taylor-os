namespace TayOs.Components.Panes.Today;

/// <summary>Pages: create, rename, restyle, reorder, hide and delete the owner's custom pages.</summary>
public sealed class PagesPaneView : ControlPaneView<CustomPagesSettingsTab>, IPaneView
{
    public const string PaneId = "pages";
    public static PaneDestination Destination { get; } = new(PaneId);

    // Links saved before Pages had its own destination still open it.
    private static readonly PaneDetailRoute[] Routes = [PaneDetailRoute.Path(PaneId).AtSegment(SettingsPaneView.PaneId)];

    public override string Id => PaneId;
    public override string Title => "Pages";
    public override string Icon => CustomPagePaneView.Glyph("page");
    public PaneGroup Group => PaneGroup.Manage;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
}
