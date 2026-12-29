using Microsoft.Extensions.DependencyInjection;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Traffic;

public static class TrafficModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds saved traffic cameras in the <c>traffic</c> schema. Each opened user gets them as <c>user.TrafficCameras</c>.
        /// Cameras are chosen from the <see cref="ITrafficCameraCatalog"/>s that camera providers register with
        /// <c>TryAddEnumerable</c>; each saved camera's source selects its catalog and snapshot reader. Each saved ski resort
        /// also gets <see cref="INearbyTrafficCameras"/> from those catalogs, read only after the owner turns them on in
        /// <see cref="ITrafficPreferences"/>.
        /// </summary>
        public ITayOsBuilder AddTraffic() =>
            builder.AddTrafficModel().AddTrafficAgentTools().AddFeatureProvider<IUserFeatureContext, TrafficCameraUserLink>()
                .AddFeatureProvider<ISkiResortFeatureContext, NearbyTrafficCamerasLink>()
                .AddUserPresence<OwnerTrafficCameras, OwnerTrafficCamerasLink>();
    }
}

/// <summary>Traffic's owner link, which adds the opened user's saved cameras, Traffic choices and agent tool scope.</summary>
internal sealed class TrafficCameraUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Host.Features.Set<ITrafficCameras>(
            ActivatorUtilities.CreateInstance<TrafficCameraStore>(context.Services, context.Host));
        context.Host.Features.Set<ITrafficPreferences>(
            ActivatorUtilities.CreateInstance<TrafficPreferenceStore>(context.Services, context.Host));
        TrafficAgentScopes.Set(context.Host, context.Services);
        return next();
    }
}
