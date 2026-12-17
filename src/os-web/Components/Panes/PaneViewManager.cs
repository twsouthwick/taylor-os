namespace TayOs.Components.Panes;

internal sealed class PaneViewManager(IEnumerable<IPaneView> panes)
{
    public IReadOnlyList<DashboardTab> Compose(PaneViewContext context) =>
        panes.Select(pane => new DashboardTab
        {
            Id = pane.Id,
            Title = pane.Title,
            Icon = pane.Icon,
            Content = pane.Render(context)
        }).ToArray();
}
