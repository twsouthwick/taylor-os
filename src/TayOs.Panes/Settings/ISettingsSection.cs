using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public interface ISettingsSection
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    string Summary => "";
    RenderFragment<PaneViewContext> Content { get; }
    IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    UserFeatureRequirement ConfiguredWhen { get; }
    IEnumerable<PaneControl> SetupActions => [];
}

public static class SettingsSections
{
    /// <summary>Holds once any section has a configured source, or null when no section is registered.</summary>
    public static UserFeatureRequirement? AnyConfigured(IEnumerable<ISettingsSection> sections) =>
        sections.Select(section => section.ConfiguredWhen).Aggregate((UserFeatureRequirement?)null,
            (any, next) => any?.Or(next) ?? next);
}

public abstract class SettingsSectionView<TControl> : ControlPaneView<TControl>, ISettingsSection where TControl : ControlPane
{
    public virtual string Summary => "";
    public abstract UserFeatureRequirement ConfiguredWhen { get; }
    public virtual IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    public virtual IEnumerable<PaneControl> SetupActions => [];
}
