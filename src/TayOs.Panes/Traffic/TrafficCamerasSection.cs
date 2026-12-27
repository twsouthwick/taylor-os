using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

public sealed class TrafficCamerasSection : SettingsSectionView<TrafficCamerasSettingsTab>
{
    public const string SectionId = "traffic-cameras";

    public override string Id => SectionId;
    public override string Title => "Traffic cameras";
    public override string Summary => "Choose cameras to follow";
    public override string Icon => "◉";

    public override UserFeatureRequirement ConfiguredWhen { get; } = UserFeatureRequirement.Any(
        [async (user, ct) => user.Features.Get<ITrafficCameras>() is { } cameras && (await cameras.ListAsync(ct)).Count > 0]);

    internal static PaneDestination Destination() => SettingsPaneView.Destination(SectionId);
}
