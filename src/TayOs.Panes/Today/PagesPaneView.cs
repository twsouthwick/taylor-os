using TayOs.Pages;

namespace TayOs.Components.Panes.Today;

/// <summary>Pages: create, rename, restyle, reorder, hide and delete the owner's custom pages.</summary>
public sealed class PagesPaneView : ControlPaneView<CustomPagesSettingsTab>, IPaneView
{
    public const string PaneId = "pages";
    public const string NewSegment = "new";

    /// <summary>The list of pages.</summary>
    public static PaneDestination Destination { get; } = new(PaneId);

    /// <summary>The new page form beside the list.</summary>
    public static PaneDestination NewPage { get; } = Destination with { Section = NewSegment };

    /// <summary>One page's settings beside the list.</summary>
    public static PaneDestination Page(string pageId) => Destination with { ItemId = pageId };

    private static readonly PaneDetailRoute[] Routes =
    [
        PaneDetailRoute.ForSection(NewSegment),
        // An unknown or malformed ID opens the list with a notice that the page doesn't exist.
        new("{pageId}", PaneRouteParameter.Text("pageId", (destination, pageId) => destination with { ItemId = pageId },
            destination => destination.Section is null && PageLayout.IsValidPageId(destination.ItemId) ? destination.ItemId : null,
            NewSegment)),
        // Links saved before Pages had its own destination still open it.
        PaneDetailRoute.Path(PaneId).AtSegment(SettingsPaneView.PaneId),
    ];

    public override string Id => PaneId;
    public override string Title => "Pages";
    public override string Icon => CustomPagePaneView.Glyph("page");
    public PaneGroup Group => PaneGroup.Manage;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
}
