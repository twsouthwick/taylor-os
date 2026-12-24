using TayOs.Components.Panes;

namespace TayOs.Components;

public sealed class DashboardTab
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Icon { get; init; }
    public PaneGroup Group { get; init; }
    public string? TabGroup { get; init; }
    public string? NavigationAlias { get; init; }
    public string? LinkId { get; init; }
    public bool ShowsWorkQueue { get; init; }
    public required PaneControlPage ControlPage { get; init; }
}
