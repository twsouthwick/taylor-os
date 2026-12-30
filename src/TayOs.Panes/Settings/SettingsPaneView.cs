using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Settings;

namespace TayOs.Components.Panes;

/// <summary>The signed-in owner's own account, personal preferences such as appearance, and the server's build revision.</summary>
public sealed class SettingsPaneView(IEnumerable<ISettingsSection> sections) : IPaneView
{
    private readonly ISettingsSection[] _sections = sections.ToArray();

    public const string PaneId = "settings";

    public string Id => PaneId;
    public string Title => "Settings";
    public string Icon => "⚙";
    public PaneGroup Group => PaneGroup.Manage;
    public PaneDestination LandingDestination => new(PaneId);

    public static PaneDestination Destination(string section, string? detail = null) => new(PaneId, section, ItemId: detail);

    // Each section keeps its own path, such as settings/appearance, though Settings shows them all on one page.
    public IReadOnlyList<PaneDetailRoute> DetailRoutes =>
        [.. SettingsSections.Routed(_sections).SelectMany(section => new[] { PaneDetailRoute.ForSection(section.Id) }
            .Concat(section.DetailRoutes.Select(route => route.WithinSection(section.Id))))];

    public RenderFragment<PaneViewContext> Content => context => builder =>
    {
        builder.OpenComponent<SettingsTab>(0);
        builder.AddComponentParameter(1, nameof(SettingsTab.Context), context);
        builder.AddComponentParameter(2, nameof(SettingsTab.Sections), _sections);
        builder.CloseComponent();
    };
}
