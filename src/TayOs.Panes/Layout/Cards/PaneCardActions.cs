using Microsoft.AspNetCore.Components;
using TayOs.Cards;

namespace TayOs.Components.Panes;

/// <summary>
/// A pane's dispatch for card actions, created by <see cref="ControlPane.CardActions"/>. Actions run through the pane's
/// <c>Handle</c>, in its user scope, and only for the owner the pane showed the card to.
/// </summary>
public sealed class PaneCardActions
{
    private readonly Func<string, bool> _canRun;

    internal PaneCardActions(Guid? owner, Func<string, bool> canRun, EventCallback<CardActionInvocation> run) =>
        (Owner, _canRun, Run) = (owner, canRun, run);

    internal Guid? Owner { get; }
    internal EventCallback<CardActionInvocation> Run { get; }

    /// <summary>Whether a handler is registered for <paramref name="verb"/>; other verbs render disabled.</summary>
    public bool CanRun(string verb) => _canRun(verb);

    internal async Task<CardActionResult?> RunAsync(SubmitAction action)
    {
        var invocation = new CardActionInvocation(action, Owner);
        await Run.InvokeAsync(invocation);
        return invocation.Result;
    }
}

/// <summary>One request from a rendered card, carrying the owner it was shown to. The pane sets the result.</summary>
public sealed class CardActionInvocation
{
    internal CardActionInvocation(SubmitAction action, Guid? owner) => (Action, Owner) = (action, owner);

    public SubmitAction Action { get; }
    internal Guid? Owner { get; }
    public CardActionResult? Result { get; internal set; }
}
