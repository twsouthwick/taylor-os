using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Components;

internal interface IPaneView
{
    string Id { get; }
    string Title { get; }
    string Icon { get; }
    RenderFragment Render(PaneViewContext context);

    static virtual void RegisterServices(IServiceCollection services) { }
}
