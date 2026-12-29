using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// The owner's saved pages. Each page is a navigation entry at <c>/p/{id}</c>, listed before the registered panes in the
/// owner's order, and renders through the same layout renderer as Today. Pages never hide themselves; hidden pages leave
/// navigation but stay reachable at their routes.
/// </summary>
public sealed class CustomPagePaneView : ControlPaneView<CustomPageTab>, IPaneView, IPaneEntrySource
{
    public const string PaneId = "page";

    private static readonly PaneDetailRoute[] Routes =
    [
        new("{pageId}", PaneRouteParameter.Create<string>("pageId",
            (string segment, out string id) => PageLayout.IsValidPageId(id = segment),
            (destination, id) => destination with { ItemId = id },
            destination => PageLayout.IsValidPageId(destination.ItemId) ? destination.ItemId : null))
    ];

    public override string Id => PaneId;
    public override string Title => "Page";
    public override string Icon => PageIcons.All[0].Glyph;
    public PaneGroup Group => PaneGroup.RouteOnly;
    public string RouteSegment => "p";
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
    public bool KeysContentByItem => true;

    public ChangeTopic EntriesChanged => IUserPages.Changed;

    /// <summary>The page at its route.</summary>
    public static PaneDestination Destination(string pageId) => new(PaneId, ItemId: pageId);

    public async Task<IReadOnlyList<PaneEntry>> ReadEntriesAsync(ITayOsUser user, CancellationToken ct)
    {
        if (user.Features.Get<IUserPages>() is not { } pages)
            return [];
        return (await pages.ListAsync(ct)).Select(page => new PaneEntry(page.Id, page.Title, Glyph(page.IconId), Destination(page.Id))
        {
            InNavigation = !page.IsHidden
        }).ToArray();
    }

    internal static string Glyph(string iconId) => (PageIcons.Find(iconId) ?? PageIcons.All[0]).Glyph;
}
