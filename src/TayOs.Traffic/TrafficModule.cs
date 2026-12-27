using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Traffic;

public static class TrafficModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds saved traffic cameras in the <c>traffic</c> schema. Each opened user gets them as <c>user.TrafficCameras</c>.
        /// Cameras are chosen from an <see cref="ITrafficCameraCatalog"/> that a provider such as <c>AddWsdot()</c> registers.
        /// </summary>
        public ITayOsBuilder AddTraffic() =>
            builder.AddTrafficModel().AddFeatureProvider<IUserFeatureContext, TrafficCameraUserLink>();
    }
}

/// <summary>Traffic's owner link, which adds the opened user's saved camera store.</summary>
internal sealed class TrafficCameraUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Host.Features.Set<ITrafficCameras>(
            ActivatorUtilities.CreateInstance<TrafficCameraStore>(context.Services, context.Host));
        return next();
    }
}
