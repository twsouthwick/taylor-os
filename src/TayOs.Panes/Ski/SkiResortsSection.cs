using TayOs.Models;
using TayOs.Mountains;
using TayOs.Services;

namespace TayOs.Components.Panes.Ski;

public sealed class SkiResortsSection : SettingsSectionView<SkiResortsSettingsTab>
{
    public const string SectionId = "ski-resorts";
    internal const string ProviderGroupId = "ski";

    public sealed class Group : IProviderGroup
    {
        public string Id => ProviderGroupId;
        public string Title => "Ski";
        public string Description => "Choose which travel conditions appear for your saved resorts.";
        public bool Claims(IntegrationProvider provider) => provider.Capabilities.Contains(typeof(IPassConditionsFeature));
    }

    public override string Id => SectionId;
    public override string Title => "Ski resorts";
    public override string Summary => "Choose resorts to follow";
    public override string Icon => "⛷";
    public override string? ConnectionGroup => SectionId;

    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Any<ISkiResort>(SkiPaneView.RefreshResortsAsync);

    public override IEnumerable<PaneControl> SetupActions =>
        [new PaneButtonControl("add-ski-resort", PaneRegion.Main,
            new("Add a ski resort", default) { Href = ConnectionRoutes.Href(Destination()), SameTab = true })];

    /// <summary>Adding a ski resort in Connections.</summary>
    internal static PaneDestination Destination() => ConnectionRoutes.Add(SectionId);
}
