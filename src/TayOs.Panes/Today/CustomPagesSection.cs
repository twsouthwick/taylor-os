using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>Manage › Pages: create, rename, restyle, reorder, hide and delete the owner's custom pages.</summary>
public sealed class CustomPagesSection : SettingsSectionView<CustomPagesSettingsTab>
{
    public const string SectionId = "pages";
    public static PaneDestination Destination { get; } = ManagePaneView.Destination(SectionId);

    public override string Id => SectionId;
    public override string Title => "Pages";
    public override string Summary => "Add, arrange and hide your pages";
    public override string Icon => CustomPagePaneView.Glyph("page");
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
}
