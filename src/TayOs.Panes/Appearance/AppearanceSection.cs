namespace TayOs.Components.Panes.Appearance;

public sealed class AppearanceSection : SettingsSectionView<AppearanceSettingsTab>
{
    public override string Id => "appearance";
    public override string Title => "Appearance";
    public override string Icon => "◐";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
}

public sealed class AppearanceSettingsTab : ControlPane
{
    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return PaneControl.For<AppearanceSettings>("appearance-settings", PaneRegion.Main);
    }
}
