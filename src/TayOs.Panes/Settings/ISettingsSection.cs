using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public interface ISettingsSection
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    RenderFragment<PaneViewContext> Content { get; }
    IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    UserFeatureRequirement ConfiguredWhen { get; }
    IEnumerable<PaneControl> SetupActions => [];
}

public abstract class SettingsSectionView<TControl> : ControlPaneView<TControl>, ISettingsSection where TControl : ControlPane
{
    public abstract UserFeatureRequirement ConfiguredWhen { get; }
    public virtual IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    public virtual IEnumerable<PaneControl> SetupActions => [];
}
