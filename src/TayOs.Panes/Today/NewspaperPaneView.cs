using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// The Newspaper starter template and its renderer: a layout of the same blocks Today places, in an editorial style. Its
/// pages are listed in navigation when a source supplies Newspaper, and <c>/newspaper</c> opens the starter page.
/// </summary>
public sealed class NewspaperPaneView(IEnumerable<ITodaySourceRequirement> sources) : ControlPaneView<NewspaperTab>, IPageTemplateView
{
    public const string PaneId = "newspaper";

    /// <summary>Its ID is the starter page's ID, so a layout saved for Newspaper before pages existed is that page's layout.</summary>
    public static PageTemplate PageTemplate { get; } = new(PaneId, "Newspaper", "paper", "newspaper") { IsStarter = true };

    public NewspaperPaneView() : this([])
    {
    }

    public override string Id => PaneId;
    public override string Title => "Newspaper";
    public override string Icon => "▤";
    public PaneGroup Group => PaneGroup.RouteOnly;
    public bool HasRootRoute => true;
    public PageTemplate Template => PageTemplate;
    public PaneVisibility Visibility { get; } = new(UserFeatureRequirement.Any(sources
        .Where(static source => source.SuppliesNewspaper)
        .Select<ITodaySourceRequirement, Func<ITayOsUser, CancellationToken, Task<bool>>>(static source => source.HasSourceAsync)));
}
