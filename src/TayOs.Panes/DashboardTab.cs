using TayOs.Components.Panes;

namespace TayOs.Components;

public sealed class DashboardTab
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Icon { get; init; }
    public string? SettingsSection { get; init; }
    public required PaneControlPage ControlPage { get; init; }
}
