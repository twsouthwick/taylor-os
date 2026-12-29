using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Cards;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes;

public sealed record PaneControlPage(RenderFragment<PaneViewContext> Content, PaneViewContext Context);

public abstract class ControlPaneView<TPane> where TPane : ControlPane
{
    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Icon { get; }

    public RenderFragment<PaneViewContext> Content => context => builder =>
    {
        builder.OpenComponent<TPane>(0);
        builder.AddComponentParameter(1, nameof(ControlPane.Title), Title);
        builder.AddComponentParameter(2, nameof(PaneComponent.Context), context);
        builder.CloseComponent();
    };
}

/// <summary>Owns a pane's feature state and typed handlers, but delegates layout and rendering to the shared shell.</summary>
public abstract class ControlPane : PaneComponent
{
    private readonly CancellationTokenSource _lifetime = new();

    protected ControlPane() => Lifetime = _lifetime.Token;

    [Parameter, EditorRequired] public string Title { get; set; } = "";

    [Parameter] public ConnectionSelection? ConnectionDetailSelection { get; set; }

    protected CancellationToken Lifetime { get; }
    /// <summary>The pane's heading, such as an owner's page title; defaults to the registered <see cref="Title"/>.</summary>
    protected virtual string DisplayTitle => Title;
    protected virtual string? Badge => null;
    protected virtual string? CommandTitle => null;
    protected virtual string? CommandLabel => null;
    protected virtual PaneArrangement Arrangement => PaneArrangement.Stacked;

    /// <summary>The current view or filter, shown on the rail's toggle when the pane is too narrow for the rail.</summary>
    protected virtual string? RailSummary => null;

    /// <summary>Names the button that returns from an item's detail to its list on narrow panes.</summary>
    protected virtual string DetailBackLabel => "Back to list";
    protected virtual EventCallback DetailBack => default;

    /// <summary>
    /// How a narrow pane shows the selected item's detail: in place of the list (the default) or as a sheet over it.
    /// A sheet's close button, Escape and a tap outside it also invoke <see cref="DetailBack"/>.
    /// </summary>
    protected virtual PaneDetailPresentation DetailPresentation => PaneDetailPresentation.Replace;

    /// <summary>Names the detail region, and titles the detail's sheet on narrow panes.</summary>
    protected virtual string DetailLabel => "Details";

    private int _detailRequest;

    /// <summary>
    /// Call when the user explicitly selects an item shown in <see cref="PaneRegion.Detail"/>. A narrow pane then shows the
    /// detail in place of the list, moves focus to it and offers a way back that restores the list's scroll and focus;
    /// a wide pane keeps the list and detail side by side.
    /// </summary>
    protected void ShowDetail() => _detailRequest++;
    protected void CloseDetail() => _detailRequest = 0;
    protected abstract IEnumerable<PaneControl> DescribeControls();
    protected virtual IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection) => [];

    protected Task FinishConnectionAddAsync(string groupId, string? itemId, string confirmation) =>
        ConnectionDetailSelection?.Kind == ConnectionDetailKind.Add && !Lifetime.IsCancellationRequested
            ? Context.ConnectionAdded.InvokeAsync(new(itemId is null ? ConnectionRoutes.List : ConnectionRoutes.Item(groupId, itemId), confirmation))
            : Task.CompletedTask;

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
        if (invocation.Owner is not { } owner || owner != Context.OwnerId || User is not { } user || user.Id != owner
            || !CardActionHandlers.TryGetValue(invocation.Action.Verb, out var handler)
            || !invocation.Action.Enabled)
        {
            invocation.Result = CardActionResult.Failed("This action isn't available.");
            return;
        }

        try
        {
            invocation.Result = await handler.RunAsync(user, new(invocation.Action.Verb, invocation.Action.Data), Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            invocation.Result = null;
        }
    }

    protected sealed override void BuildRenderTree(RenderTreeBuilder builder)
    {
        if (ConnectionDetailSelection is { } selection)
        {
            foreach (var control in DescribeConnectionControls(selection).Where(control => control.Visible))
            {
                builder.OpenComponent<PaneControlContent>(0);
                builder.SetKey(control.Id);
                builder.AddComponentParameter(1, nameof(PaneControlContent.Control), control);
                builder.AddComponentParameter(2, nameof(PaneControlContent.Context), Context);
                builder.CloseComponent();
            }
            return;
        }

        builder.OpenComponent<PaneControlShell>(0);
        builder.AddComponentParameter(1, nameof(PaneControlShell.Title), DisplayTitle);
        builder.AddComponentParameter(2, nameof(PaneControlShell.Badge), Badge);
        builder.AddComponentParameter(3, nameof(PaneControlShell.Context), Context);
        builder.AddComponentParameter(4, nameof(PaneControlShell.Arrangement), Arrangement);
        builder.AddComponentParameter(5, nameof(PaneControlShell.Controls), DescribeControls().ToArray());
        builder.AddComponentParameter(6, nameof(PaneControlShell.CommandTitle), CommandTitle);
        builder.AddComponentParameter(7, nameof(PaneControlShell.CommandLabel), CommandLabel);
        builder.AddComponentParameter(8, nameof(PaneControlShell.RailSummary), RailSummary);
        builder.AddComponentParameter(9, nameof(PaneControlShell.BackLabel), DetailBackLabel);
        builder.AddComponentParameter(10, nameof(PaneControlShell.DetailRequest), _detailRequest);
        builder.AddComponentParameter(11, nameof(PaneControlShell.DetailBack), DetailBack);
        builder.AddComponentParameter(12, nameof(PaneControlShell.DetailPresentation), DetailPresentation);
        builder.AddComponentParameter(13, nameof(PaneControlShell.DetailLabel), DetailLabel);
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
