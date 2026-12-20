using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes;

public sealed record PaneControlPage(Type ControllerType, PaneViewContext Context);

public abstract class ControlPaneView<TPane> where TPane : ControlPane
{
    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Icon { get; }
    public Type ControlPaneType => typeof(TPane);
}

/// <summary>Owns a pane's feature state and typed handlers, but delegates layout and rendering to the shared shell.</summary>
public abstract class ControlPane : PaneComponent
{
    private readonly CancellationTokenSource _lifetime = new();

    protected ControlPane() => Lifetime = _lifetime.Token;

    [Parameter, EditorRequired] public string Title { get; set; } = "";

    protected CancellationToken Lifetime { get; }
    protected virtual string? Badge => null;
    protected virtual string? CommandTitle => null;
    protected virtual string? CommandLabel => null;
    protected virtual PaneArrangement Arrangement => PaneArrangement.Stacked;
    protected abstract IEnumerable<PaneControl> DescribeControls();

    protected EventCallback Handle(Func<Task> handler) =>
        EventCallback.Factory.Create(this, () => Lifetime.IsCancellationRequested ? Task.CompletedTask : handler());

    protected EventCallback<T> Handle<T>(Func<T, Task> handler) =>
        EventCallback.Factory.Create<T>(this, input => Lifetime.IsCancellationRequested ? Task.CompletedTask : handler(input));

    protected EventCallback Bind<T>(T input, Func<T, Task> handler) => Handle(() => handler(input));

    protected sealed override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<PaneControlShell>(0);
        builder.AddComponentParameter(1, nameof(PaneControlShell.Title), Title);
        builder.AddComponentParameter(2, nameof(PaneControlShell.Badge), Badge);
        builder.AddComponentParameter(3, nameof(PaneControlShell.Context), Context);
        builder.AddComponentParameter(4, nameof(PaneControlShell.Arrangement), Arrangement);
        builder.AddComponentParameter(5, nameof(PaneControlShell.Controls), DescribeControls().ToArray());
        builder.AddComponentParameter(6, nameof(PaneControlShell.CommandTitle), CommandTitle);
        builder.AddComponentParameter(7, nameof(PaneControlShell.CommandLabel), CommandLabel);
        builder.CloseComponent();
    }

    protected sealed override void Dispose(bool disposing)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        DisposeControls();
    }

    protected virtual void DisposeControls() { }
}
