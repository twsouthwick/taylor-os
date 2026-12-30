using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public interface ISettingsSection
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    string Summary => "";

    /// <summary>
    /// The <see cref="IConnectionGroup.Id"/> that shows this section's content in Connections. Such a section isn't shown in
    /// Settings; it still supplies its setup actions and onboarding. Any other section is one of the owner's own preferences,
    /// such as appearance, shown in Settings.
    /// </summary>
    string? ConnectionGroup => null;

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

    /// <summary>Sections shown in Settings, each with its own route, in registration order.</summary>
    public static IEnumerable<ISettingsSection> Routed(IEnumerable<ISettingsSection> sections) =>
        sections.Where(section => section.ConnectionGroup is null);
}

public abstract class SettingsSectionView<TControl> : ControlPaneView<TControl>, ISettingsSection where TControl : ControlPane
{
    public virtual string Summary => "";
    public virtual string? ConnectionGroup => null;
    public abstract UserFeatureRequirement ConfiguredWhen { get; }
    public virtual IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    public virtual IEnumerable<PaneControl> SetupActions => [];
}
