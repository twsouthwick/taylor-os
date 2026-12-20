namespace TayOs.Components.Panes;

public sealed class PaneViewManager(IEnumerable<IPaneView> panes)
{
    public IReadOnlyList<DashboardTab> Compose(PaneViewContext context) =>
        panes.Select(pane =>
        {
            var controlPane = pane.ControlPaneType;
            return new DashboardTab
            {
                Id = pane.Id,
                Title = pane.Title,
                Icon = pane.Icon,
                SettingsSection = pane.SettingsSection,
                ControlPage = controlPane is not null ? new(controlPane, context) : null,
                Content = controlPane is null ? pane.Render(context) : null
            };
        }).ToArray();

    public IEnumerable<PaneControl> TodayControls() => panes.SelectMany(pane => pane.TodayControls);
}
