namespace TayOs.Components.Panes.Today;

/// <summary>Manage › Pages: create, rename, restyle, reorder, hide and delete the owner's custom pages.</summary>
public sealed class CustomPagesPaneView : ControlPaneView<CustomPagesSettingsTab>, IPaneView
{
    public const string PaneId = "pages";

    public override string Id => PaneId;
    public override string Title => "Pages";
    public override string Icon => CustomPagePaneView.Glyph("page");
    public PaneGroup Group => PaneGroup.Manage;

    // Pages used to be a Settings section; its old link still opens here.
    public IReadOnlyList<PaneRouteAlias> RouteAliases { get; } = [new("settings/pages")];
}
