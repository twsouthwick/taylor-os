using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

public sealed class TrafficPaneView : ControlPaneView<TrafficTab>, IPaneView
{
    public const string PaneId = "traffic";

    public override string Id => PaneId;
    public override string Title => "Traffic";
    public override string Icon => "▣";

    public PaneVisibility Visibility { get; } = new(UserFeatureRequirement.Any(
        [async (user, ct) => user.Features.Get<ITrafficCameras>() is { } cameras && (await cameras.ListAsync(ct)).Count > 0]));

    public PaneDestination? SetupDestination => TrafficCamerasSection.Destination();
}
