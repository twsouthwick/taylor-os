using TayOs.Models;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

public sealed class TrafficCamerasSection : SettingsSectionView<TrafficCamerasSettingsTab>
{
    public const string SectionId = "traffic-cameras";
    internal const string GroupId = "traffic";

    public sealed class Group : IProviderGroup
    {
        public string Id => GroupId;
        public string Title => "Traffic";
        public string Description => "See snapshots from traffic cameras you choose to follow.";
        public bool Claims(IntegrationProvider provider) =>
            provider.Capabilities.Contains(typeof(ITrafficCameraCatalog)) ||
            provider.SetupCapabilities.Contains(typeof(ITrafficCameraCatalog));
        public PaneButton NextStep => new("Choose cameras", default) { Href = ConnectionRoutes.Href(Destination()), SameTab = true };
        public PaneButton Configure(IntegrationProvider provider) => NextStep;
    }

    public override string Id => SectionId;
    public override string Title => "Traffic cameras";
    public override string ConnectionGroup => SectionId;
    public override string Summary => "Choose cameras to follow";
    public override string Icon => "◉";

    internal static UserFeatureRequirement HasCameras { get; } =
        UserFeatureRequirement.Any<OwnerTrafficCameras>(static (user, ct) => user.ReadPresenceAsync<OwnerTrafficCameras>(ct));

    public override UserFeatureRequirement ConfiguredWhen => HasCameras;

    /// <summary>Choosing cameras in Connections.</summary>
    internal static PaneDestination Destination() => ConnectionRoutes.Add(SectionId);
}
