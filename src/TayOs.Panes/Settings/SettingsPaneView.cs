using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Appearance;
using TayOs.Components.Panes.Settings;

namespace TayOs.Components.Panes;

public sealed class SettingsPaneView(SettingsBuildInfo? build = null) : IPaneView
{
    private static readonly AppearanceSection Appearance = new();

    public const string PaneId = "settings";

    public string Id => PaneId;
    public string Title => "Settings";
    public string Icon => "⚙";
    public PaneGroup Group => PaneGroup.Manage;
    public IReadOnlyList<PaneDetailRoute> DetailRoutes => [PaneDetailRoute.ForSection(Appearance.Id)];

    public RenderFragment<PaneViewContext> Content => context => builder =>
    {
        builder.OpenComponent<SettingsTab>(0);
        builder.AddComponentParameter(1, nameof(SettingsTab.Revision), build?.Revision);
        builder.AddComponentParameter(2, nameof(SettingsTab.Appearance), Appearance.Content(context));
        builder.CloseComponent();
    };
}

public sealed record SettingsBuildInfo(string? Revision);
