using TayOs.Models;
using TayOs.Mountains;
using TayOs.Services;

namespace TayOs.Components.Panes.Ski;

public sealed class SkiPaneView : ControlPaneView<SkiTab>, IPaneView
{
    public const string PaneId = "ski";
    public const string PaneIcon = "⛷";

    public override string Id => PaneId;
    public override string Title => "Ski";
    public override string Icon => PaneIcon;

    public PaneVisibility Visibility => PaneVisibility.WhenUserHas<ISkiResort>(RefreshResortsAsync);
    public PaneDestination? SetupDestination => SkiResortsSection.Destination();
    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<SkiTodayCard>("ski-today", PaneRegion.Side)];

    internal static Task RefreshResortsAsync(ITayOsUser user, CancellationToken ct) =>
        user.Features.Get<IUserSkiResorts>() is { } resorts ? resorts.ListAsync(ct) : Task.CompletedTask;
}
