using TayOs.Cards;

namespace TayOs.Components.Panes;

public sealed record PaneCardControl(string Id, PaneRegion Region, Card Card)
    : PaneControl(Id, Region), PaneControl.ComponentControl
{
    Type PaneControl.ComponentControl.Type => typeof(Layout.Cards.CardView);
    object PaneControl.ComponentControl.Model => Card;

    /// <summary>The pane's action dispatch. Without it, links still open but every submit action is disabled.</summary>
    public PaneCardActions? Actions { get; init; }

    IEnumerable<KeyValuePair<string, object?>> PaneControl.ComponentControl.Parameters =>
        Actions is null ? [] : [new(nameof(Layout.Cards.CardView.Actions), Actions)];
}
