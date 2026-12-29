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

    public override UserFeatureRequirement ConfiguredWhen { get; } = UserFeatureRequirement.Any(
        [async (user, ct) => user.Features.Get<ITrafficCameras>() is { } cameras && (await cameras.ListAsync(ct)).Count > 0]);

    /// <summary>Choosing cameras in Connections.</summary>
    internal static PaneDestination Destination() => ConnectionRoutes.Add(SectionId);
}
