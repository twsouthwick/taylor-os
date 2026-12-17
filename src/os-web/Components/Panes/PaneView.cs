using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

internal abstract class PaneView<TComponent>
    where TComponent : PaneComponent
{
    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Icon { get; }

    public RenderFragment Render(PaneViewContext context) => builder =>
    {
        builder.OpenComponent<TComponent>(0);
        builder.AddAttribute(1, nameof(PaneComponent.Context), context);
        builder.CloseComponent();
    };
}
