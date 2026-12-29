using TayOs.Mountains;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

internal sealed class WsdotPassConditionsLink(WsdotPassFeed feed) : IFeatureProvider<ISkiResortFeatureContext>
{
    internal static IntegrationProvider Registration { get; } = new("wsdot-pass-conditions", "Mountain pass conditions")
    {
        Description = "Show WSDOT road conditions and restrictions near your saved ski resorts.",
        Capabilities = [typeof(IPassConditionsFeature)],
        RequiresSetup = true,
    };

    public ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var resort = context.Host;
        // Include the 60 km buffer around Washington, even for resorts across state and national borders.
        if (resort.Latitude is >= 44.9 and <= 49.7 && resort.Longitude is >= -125.7 and <= -116.0)
            resort.Features.AddPassConditions(new Feature(context.User, feed, new(resort.Latitude, resort.Longitude)));
        return next();
    }

    private sealed class Feature(ITayOsUser owner, WsdotPassFeed feed, TrafficCameraLocation location) : IPassConditionsFeature
    {
        public async Task<PassConditionsReport?> ReadAsync(CancellationToken ct)
        {
            if (!await owner.Providers.IsEnabledAsync(WsdotCameraCatalog.Registration.Id, ct)
                || !await owner.Providers.IsEnabledAsync(Registration.Id, ct))
                return new([]) { SetupServiceIds = [Registration.Id] };

            return await feed.ReadAsync(location, ct) is { } passes ? new(passes) : null;
        }
    }
}
