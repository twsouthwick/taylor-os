namespace TayOs.Components.Panes;

public sealed class PaneViewManager(IEnumerable<IPaneView> panes)
{
    public IReadOnlyList<DashboardTab> Compose(PaneViewContext context) =>
        panes.Select(pane => new DashboardTab
        {
            Id = pane.Id,
            Title = pane.Title,
            Icon = pane.Icon,
            Group = pane.Group,
            TabGroup = pane.TabGroup,
            NavigationAlias = pane.NavigationAlias,
            LinkId = pane.LinkId,
            ShowsWorkQueue = pane.ShowsWorkQueue,
            ControlPage = new(pane.ControlPaneType, context)
        }).ToArray();

    public IEnumerable<PaneControl> TodayControls() => panes.SelectMany(pane => pane.TodayControls);
}
