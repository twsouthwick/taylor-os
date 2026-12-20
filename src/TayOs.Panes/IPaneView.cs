using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components.Panes;

public interface IPaneView
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    string? SettingsSection => null;
    RenderFragment Render(PaneViewContext context);

    /// <summary>Cards this pane contributes to the Today dashboard.</summary>
    IEnumerable<TodayItem> TodayItems => [];

    static virtual void RegisterServices(IServiceCollection services) { }
}
