using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components.Panes;

public interface IPaneView
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    string? SettingsSection => null;
    Type? ControlPaneType => null;
    RenderFragment Render(PaneViewContext context) =>
        throw new NotSupportedException($"Pane '{Id}' does not define a legacy renderer.");

    /// <summary>Controls this pane contributes to Today, in declaration order.</summary>
    IEnumerable<PaneControl> TodayControls => [];

    static virtual void RegisterServices(IServiceCollection services) { }
}
