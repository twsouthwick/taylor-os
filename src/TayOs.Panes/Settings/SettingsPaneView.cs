using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Settings;

namespace TayOs.Components.Panes;

public sealed class SettingsPaneView(IEnumerable<ISettingsSection> sections) : IPaneView
{
    private readonly ISettingsSection[] _sections = sections.ToArray();

    public const string PaneId = "settings";

    /// <summary>The section where the owner turns integration providers on and off.</summary>
    public const string ProvidersSection = "providers";
    public string Id => PaneId;
    public string Title => "Settings";
    public string Icon => "⚙";
    public PaneGroup Group => PaneGroup.Manage;
    public PaneDestination LandingDestination => new(PaneId);

    public static PaneDestination Destination(string section, string? detail = null) => new(PaneId, section, ItemId: detail);

    public static string SectionHref(string section) => $"./{PaneId}/{section}";

    /// <summary>The link to a provider group's card on Providers.</summary>
    public static string ProviderGroupHref(string groupId) => $"{SectionHref(ProvidersSection)}#{ProviderGroupAnchor(groupId)}";

    /// <summary>The element ID of a provider group's card on Providers.</summary>
    public static string ProviderGroupAnchor(string groupId) => $"provider-goal-{groupId}";

    public IReadOnlyList<PaneDetailRoute> DetailRoutes =>
        [.. _sections.SelectMany(section => new[] { PaneDetailRoute.ForSection(section.Id) }
            .Concat(section.DetailRoutes.Select(route => route.WithinSection(section.Id))))];

    public RenderFragment<PaneViewContext> Content => context => builder =>
    {
        builder.OpenComponent<SettingsTab>(0);
        builder.AddComponentParameter(1, nameof(SettingsTab.Context), context);
        builder.AddComponentParameter(2, nameof(SettingsTab.Sections), _sections);
        builder.CloseComponent();
    };
}
