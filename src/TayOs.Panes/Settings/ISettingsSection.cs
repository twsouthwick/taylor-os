using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public interface ISettingsSection
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    string Summary => "";

    /// <summary>
    /// The <see cref="IConnectionGroup.Id"/> that shows this section's content in Connections. Such a section has no Settings
    /// route or index entry of its own; it still supplies its setup actions and onboarding.
    /// </summary>
    string? ConnectionGroup => null;

    /// <summary>Whether the Settings index lists the section. An unlisted section keeps its route.</summary>
    bool Listed => true;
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

    /// <summary>Sections with their own Settings route, in registration order.</summary>
    public static IEnumerable<ISettingsSection> Routed(IEnumerable<ISettingsSection> sections) =>
        sections.Where(section => section.ConnectionGroup is null);
}

public abstract class SettingsSectionView<TControl> : ControlPaneView<TControl>, ISettingsSection where TControl : ControlPane
{
    public virtual string Summary => "";
    public virtual string? ConnectionGroup => null;
    public virtual bool Listed => true;
    public abstract UserFeatureRequirement ConfiguredWhen { get; }
    public virtual IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    public virtual IEnumerable<PaneControl> SetupActions => [];
}
