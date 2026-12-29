using TayOs.Models;
using TayOs.Mountains;

namespace TayOs.Components.Panes.Ski;

public sealed class SkiResortsSection : SettingsSectionView<SkiResortsSettingsTab>
{
    public const string SectionId = "ski-resorts";

    public override string Id => SectionId;
    public override string Title => "Ski resorts";
    public override string Summary => "Choose resorts to follow";
    public override string Icon => "⛷";

    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Any<ISkiResort>(SkiPaneView.RefreshResortsAsync);

    public override IEnumerable<PaneControl> SetupActions =>
        [new PaneButtonControl("add-ski-resort", PaneRegion.Main,
            new("Add a ski resort", default) { Href = SettingsPaneView.SectionHref(SectionId), SameTab = true })];

    internal static PaneDestination Destination() => SettingsPaneView.Destination(SectionId);
}
