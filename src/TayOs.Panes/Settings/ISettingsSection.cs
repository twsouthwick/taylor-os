using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public interface ISettingsSection
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    string Summary => "";

    /// <summary>
    /// The <see cref="IConnectionGroup.Id"/> that shows this section's content in Connections. The section has no route of
    /// its own; it supplies its setup actions and onboarding.
    /// </summary>
    string? ConnectionGroup => null;

    RenderFragment<PaneViewContext> Content { get; }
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
    public virtual string? ConnectionGroup => null;
    public abstract UserFeatureRequirement ConfiguredWhen { get; }
    public virtual IEnumerable<PaneControl> SetupActions => [];
}
