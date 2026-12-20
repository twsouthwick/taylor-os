namespace TayOs.Components.Panes;

public sealed class PaneViewManager(IEnumerable<IPaneView> panes)
{
    public IReadOnlyList<DashboardTab> Compose(PaneViewContext context) =>
        panes.Select(pane => new DashboardTab
        {
            Id = pane.Id,
            Title = pane.Title,
            Icon = pane.Icon,
            SettingsSection = pane.SettingsSection,
            Content = pane.Render(context)
        }).ToArray();

    public IReadOnlyList<TodayItem> TodayItems() => panes.SelectMany(pane => pane.TodayItems).ToArray();
}
