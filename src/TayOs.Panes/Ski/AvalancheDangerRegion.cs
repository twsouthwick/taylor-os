using Microsoft.AspNetCore.Components;
using TayOs.Mountains;
using TayOs.Services;

namespace TayOs.Components.Panes.Ski;

public sealed class AvalancheDangerRegion : ISkiResortCardRegion
{
    public string Id => "avalanche-danger";

    public bool Applies(ISkiResort resort) => resort.Features.GetAll<IAvalancheDangerFeature>().Count != 0;

    public RenderFragment Render(SkiResortRegionContext context) => builder =>
    {
        builder.OpenComponent<AvalancheDangerCard>(0);
        builder.AddComponentParameter(1, nameof(AvalancheDangerCard.Features), context.Resort.Features.GetAll<IAvalancheDangerFeature>());
        builder.CloseComponent();
    };
}
