using Microsoft.AspNetCore.Components;
using TayOs.Mountains;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Ski;

/// <summary>
/// Shows the traffic cameras near a resort that has <see cref="INearbyTrafficCameras"/>. <paramref name="settings"/> opens
/// the Settings tab where the owner turns nearby cameras on and chooses camera sources; cameras can't be added from the card.
/// </summary>
public sealed class SkiNearbyCamerasRegion(PaneDestination settings) : ISkiResortCardRegion
{
    public const string RegionId = "traffic-cameras";

    public string Id => RegionId;
    public int Order => 100;

    public bool Applies(ISkiResort resort) => resort.Features.Get<INearbyTrafficCameras>() is not null;

    public RenderFragment Render(SkiResortRegionContext context) => builder =>
    {
        builder.OpenComponent<SkiNearbyCameras>(0);
        builder.AddComponentParameter(1, nameof(SkiNearbyCameras.Feature), context.Resort.Features.Get<INearbyTrafficCameras>());
        builder.AddComponentParameter(2, nameof(SkiNearbyCameras.Context), context);
        builder.AddComponentParameter(3, nameof(SkiNearbyCameras.Settings), settings);
        builder.CloseComponent();
    };
}
