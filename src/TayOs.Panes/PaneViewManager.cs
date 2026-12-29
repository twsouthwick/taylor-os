using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Components.Panes;

public sealed record PaneVisibilitySnapshot(IReadOnlySet<string> HiddenPanes, bool DefaultPaneConfirmed);

public sealed class PaneViewManager(IEnumerable<IPaneView> panes)
{
    public IReadOnlyList<DashboardTab> Compose(PaneViewContext context, IReadOnlySet<string>? hiddenPanes = null)
    {
        context = context with { HiddenPanes = hiddenPanes };
        return panes.Where(pane => hiddenPanes?.Contains(pane.Id) != true).Select(pane => new DashboardTab
        {
            Id = pane.Id,
            Title = pane.Title,
            Icon = pane.Icon,
            Group = pane.Group,
            TabGroup = pane.TabGroup,
            ShowsWorkQueue = pane.ShowsWorkQueue,
            ControlPage = new(pane.Content, context)
        }).ToArray();
    }

    /// <param name="previous">The owner's last snapshot, which a pane hidden once its requirement holds keeps after a failed read.</param>
    public async Task<PaneVisibilitySnapshot> ReadVisibilityAsync(ITayOsUser user, IPaneFailures failures, ILogger logger,
        PaneVisibilitySnapshot? previous, CancellationToken ct)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var defaultConfirmed = false;
        foreach (var pane in panes)
        {
            var available = pane.Visibility.Requirement is { } requirement
                ? await requirement.ReadAsync(user, failures, logger, ct) : true;
            if (pane.Visibility.HiddenWhenMet
                    ? available ?? previous?.HiddenPanes.Contains(pane.Id) == true
                    : available is false)
                hidden.Add(pane.Id);
            if (pane.IsDefaultRoute)
                defaultConfirmed = available is true;
        }
        return new(hidden, defaultConfirmed);
    }

    public IEnumerable<PaneControl> TodayControls() => panes.SelectMany(pane => pane.TodayControls);
}
