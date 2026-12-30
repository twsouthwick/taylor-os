using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Manage;

namespace TayOs.Components.Panes;

public sealed class ManagePaneView(IEnumerable<ISettingsSection> sections) : IPaneView
{
    private readonly ISettingsSection[] _sections = sections.ToArray();

    public const string PaneId = "manage";

    public string Id => PaneId;
    public string Title => "Manage";
    public string Icon => "☷";
    public PaneGroup Group => PaneGroup.Manage;
    public PaneDestination LandingDestination => new(PaneId);

    public static PaneDestination Destination(string section, string? detail = null) => new(PaneId, section, ItemId: detail);

    // Sections keep their existing canonical URLs, including links stored in outstanding OAuth state.
    public IReadOnlyList<PaneDetailRoute> DetailRoutes =>
        [.. SettingsSections.Routed(_sections).SelectMany(section => new[] { PaneDetailRoute.ForSection(section.Id) }
            .Concat(section.DetailRoutes.Select(route => route.WithinSection(section.Id))))
            .Select(route => route.AtSegment(SettingsPaneView.PaneId))];

    public RenderFragment<PaneViewContext> Content => context => builder =>
    {
        builder.OpenComponent<ManageTab>(0);
        builder.AddComponentParameter(1, nameof(ManageTab.Context), context);
        builder.AddComponentParameter(2, nameof(ManageTab.Sections), _sections);
        builder.CloseComponent();
    };
}
