using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes;

/// <summary>Where a <see cref="TodayItem"/> is placed on the Today dashboard.</summary>
public enum TodayItemPlacement
{
    Main,
    Side,
    Top,
    Primary
}

/// <summary>
/// A card a pane contributes to the Today dashboard. Today renders every registered item in pane registration
/// order, then item order, within its placement.
/// </summary>
public sealed record TodayItem(string Id, TodayItemPlacement Placement, Func<PaneViewContext, RenderFragment> Render)
{
    public static TodayItem For<TComponent>(string id, TodayItemPlacement placement = TodayItemPlacement.Side)
        where TComponent : PaneComponent =>
        new(id, placement, context => builder =>
        {
            builder.OpenComponent<TComponent>(0);
            builder.AddAttribute(1, nameof(PaneComponent.Context), context);
            builder.CloseComponent();
        });
}
