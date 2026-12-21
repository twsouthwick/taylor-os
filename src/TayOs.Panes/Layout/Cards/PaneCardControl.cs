using TayOs.Cards;

namespace TayOs.Components.Panes;

public sealed record PaneCardControl(string Id, PaneRegion Region, Card Card)
    : PaneControl(Id, Region), PaneControl.ComponentControl
{
    Type PaneControl.ComponentControl.Type => typeof(Layout.Cards.CardView);
    object PaneControl.ComponentControl.Model => Card;
}
