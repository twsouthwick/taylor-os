using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Cards;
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

    [Inject]
    private IServiceProvider ScopeServices { get; set; } = default!;

    private PaneCardActions? _cardActions;
    private IReadOnlyDictionary<string, ICardActionHandler>? _cardActionHandlers;

    /// <summary>
    /// Dispatches card actions to the registered <see cref="ICardActionHandler"/> for each verb through <see cref="Handle{T}"/>.
    /// Actions are cancelled with the pane and refused once the owner changes. Pass it to <see cref="PaneCardControl.Actions"/>.
    /// </summary>
    protected PaneCardActions CardActions =>
        _cardActions is { } actions && actions.Owner == Context.OwnerId
            ? actions
            : _cardActions = new(Context.OwnerId, verb => CardActionHandlers.ContainsKey(verb),
                Handle<CardActionInvocation>(RunCardActionAsync));

    private IReadOnlyDictionary<string, ICardActionHandler> CardActionHandlers => _cardActionHandlers ??=
        ScopeServices.GetServices<ICardActionHandler>().ToDictionary(handler => handler.Verb, StringComparer.Ordinal);

    private async Task RunCardActionAsync(CardActionInvocation invocation)
    {
        if (!IsCurrentOwner(invocation.Owner)
            || !CardActionHandlers.TryGetValue(invocation.Action.Verb, out var handler)
            || !invocation.Action.Enabled)
        {
            invocation.Result = CardActionResult.Failed("This action isn't available.");
            return;
        }

        try
        {
            invocation.Result = await handler.RunAsync(new(invocation.Action.Verb, invocation.Action.Data), Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            invocation.Result = null;
        }
    }

    private bool IsCurrentOwner(Guid? owner)
    {
        try
        {
            return owner is { } id && id == Context.OwnerId && CurrentUser?.User.Id == id;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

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
