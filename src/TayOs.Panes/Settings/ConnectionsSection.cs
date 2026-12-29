namespace TayOs.Components.Panes.Settings;

/// <summary>Everything the owner has connected, grouped by the registered <see cref="IConnectionGroup"/>s.</summary>
public sealed class ConnectionsSection : SettingsSectionView<ConnectionsTab>
{
    public override string Id => ConnectionRoutes.SectionId;
    public override string Title => "Connections";
    public override string Summary => "Accounts, feeds, places and services";
    public override string Icon => "⇄";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    public override IReadOnlyList<PaneDetailRoute> DetailRoutes => ConnectionRoutes.DetailRoutes;
}
