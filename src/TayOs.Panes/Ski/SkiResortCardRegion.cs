using Microsoft.AspNetCore.Components;
using TayOs.Mountains;

namespace TayOs.Components.Panes.Ski;

/// <summary>
/// A region of a resort's card in the Ski pane that shows one feature, such as forecast snowfall. The card renders a region
/// only when the resort has its feature, so a story that adds a resort feature registers its region from the host's Ski pane
/// inputs with <c>TryAddEnumerable</c> instead of changing the card.
/// </summary>
public interface ISkiResortCardRegion
{
    /// <summary>A stable ID, unique among the card's regions.</summary>
    string Id { get; }

    /// <summary>The region's place on the card; ties keep registration order.</summary>
    int Order => 0;

    /// <summary>Whether the resort has this region's feature.</summary>
    bool Applies(ISkiResort resort);

    /// <summary>Renders the region for a resort it <see cref="Applies"/> to.</summary>
    RenderFragment Render(SkiResortRegionContext context);
}

/// <summary>What a region renders with: the resort and the owner's elevation unit.</summary>
public sealed record SkiResortRegionContext(ISkiResort Resort, SkiElevationUnit Unit);

/// <summary>
/// A region shown when the resort has <typeparamref name="TFeature"/>, rendered by <typeparamref name="TRenderer"/>, which
/// receives the feature and the region context.
/// </summary>
public class SkiResortCardRegion<TFeature, TRenderer>(string id, int order = 0) : ISkiResortCardRegion
    where TFeature : class where TRenderer : SkiResortRegionComponent<TFeature>
{
    public string Id => id;
    public int Order => order;

    public bool Applies(ISkiResort resort) => resort.Features.Get<TFeature>() is not null;

    public RenderFragment Render(SkiResortRegionContext context) => builder =>
    {
        builder.OpenComponent<TRenderer>(0);
        builder.AddComponentParameter(1, nameof(SkiResortRegionComponent<TFeature>.Feature), context.Resort.Features.Get<TFeature>());
        builder.AddComponentParameter(2, nameof(SkiResortRegionComponent<TFeature>.Context), context);
        builder.CloseComponent();
    };
}

/// <summary>Renders one feature on a resort card.</summary>
public abstract class SkiResortRegionComponent<TFeature> : ComponentBase where TFeature : class
{
    [Parameter, EditorRequired] public TFeature Feature { get; set; } = default!;
    [Parameter, EditorRequired] public SkiResortRegionContext Context { get; set; } = default!;
}
