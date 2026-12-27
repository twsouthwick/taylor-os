using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

public interface ISettingsSection
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    string Summary => "";

    /// <summary>
    /// The <see cref="IProviderGroup.Id"/> this section belongs to. While that group is registered, the section leaves the
    /// Settings index and is linked from the group's card on Providers. Null, or an unregistered group, keeps it top-level.
    /// </summary>
    string? ProviderGroup => null;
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

    /// <summary>The registered group a section is nested in, or null when the section is top-level.</summary>
    public static IProviderGroup? NestedIn(ISettingsSection section, IEnumerable<IProviderGroup> groups) =>
        section.ProviderGroup is { } id ? groups.FirstOrDefault(group => group.Id == id) : null;
}

public abstract class SettingsSectionView<TControl> : ControlPaneView<TControl>, ISettingsSection where TControl : ControlPane
{
    public virtual string Summary => "";
    public virtual string? ProviderGroup => null;
    public abstract UserFeatureRequirement ConfiguredWhen { get; }
    public virtual IReadOnlyList<PaneDetailRoute> DetailRoutes => [];
    public virtual IEnumerable<PaneControl> SetupActions => [];
}
