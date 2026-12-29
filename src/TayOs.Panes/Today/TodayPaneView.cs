using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// The Today starter template and its renderer. Owners get a Today page on first use; its pages and <c>/today</c> render
/// with Today's command bar, setup welcome, notices and Paper link, and leave navigation until a source is set up.
/// </summary>
public sealed class TodayPaneView(IEnumerable<ITodaySourceRequirement> sources) : ControlPaneView<TodayTab>, IPageTemplateView, ITypedPageBlockSource
{
    public const string PaneId = "today";

    /// <summary>Its ID is the starter page's ID, so a layout saved for Today before pages existed is that page's layout.</summary>
    public static PageTemplate PageTemplate { get; } = new(PaneId, "Today", "clock", "grid") { IsStarter = true };

    public TodayPaneView() : this([])
    {
    }

    public override string Id => PaneId;
    public override string Title => "Today";
    public override string Icon => "◷";
    public bool IsDefaultRoute => true;
    public PaneGroup Group => PaneGroup.RouteOnly;
    public bool HasRootRoute => true;
    public PageTemplate Template => PageTemplate;
    IEnumerable<TayOs.Pages.PageBlockInfo> ITypedPageBlockSource.PageBlocks => TodayBlockInfo.All;
    public PaneVisibility Visibility { get; } = new(UserFeatureRequirement.Any(sources
        .Select<ITodaySourceRequirement, Func<ITayOsUser, CancellationToken, Task<bool>>>(static source => source.HasSourceAsync)));
}
