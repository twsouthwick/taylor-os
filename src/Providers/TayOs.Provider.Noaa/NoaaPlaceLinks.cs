using TayOs.Services;

namespace TayOs.Provider.Noaa;

/// <summary>
/// Where NOAA/NWS publishes radar and alerts: generous boxes around the US states and territories, checked without a network
/// call. A point inside a box but outside the service's coverage still gets a not-covered report from the service.
/// </summary>
internal static class NoaaCoverage
{
    private static readonly (double South, double North, double West, double East)[] Areas =
    [
        (24, 50, -125, -66),      // Contiguous United States
        (51, 72, -180, -129),     // Alaska
        (51, 53, 172, 180),       // Western Aleutians
        (18, 23, -161, -154),     // Hawaii
        (17, 19, -68, -64),       // Puerto Rico and the US Virgin Islands
        (13, 21, 144, 146.5),     // Guam and the Northern Mariana Islands
        (-15, -11, -171.5, -168), // American Samoa
    ];

    public static bool Covers(IWeatherPlace place) => Areas.Any(area =>
        place.Latitude >= area.South && place.Latitude <= area.North
        && place.Longitude >= area.West && place.Longitude <= area.East);
}

/// <summary>Binds NOAA/NWS radar to places inside NOAA/NWS coverage.</summary>
internal sealed class NoaaRadarLink(NoaaRadarProvider provider) : IFeatureProvider<IWeatherPlaceFeatureContext>
{
    public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (NoaaCoverage.Covers(context.Host))
            context.Host.Features.Set<IRadarFeature>(new Radar(provider, context.User.Providers, context.Host.Latitude, context.Host.Longitude));
        return next();
    }

    private sealed class Radar(NoaaRadarProvider provider, IUserProviders choices, double latitude, double longitude) : IRadarFeature
    {
        public async Task<RadarReport> ReadRadarAsync(CancellationToken ct)
        {
            await choices.RequireEnabledAsync(NoaaExtensions.Registration, ct);
            return await provider.ReadRadarAsync(latitude, longitude, ct);
        }
    }
}

/// <summary>Binds National Weather Service alerts to places inside NOAA/NWS coverage.</summary>
internal sealed class NwsAlertLink(NwsAlertProvider provider) : IFeatureProvider<IWeatherPlaceFeatureContext>
{
    public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (NoaaCoverage.Covers(context.Host))
            context.Host.Features.Set<IAlertFeature>(new Alerts(provider, context.User.Providers, context.Host.Latitude, context.Host.Longitude));
        return next();
    }

    private sealed class Alerts(NwsAlertProvider provider, IUserProviders choices, double latitude, double longitude) : IAlertFeature
    {
        public async Task<AlertReport> ReadAlertsAsync(CancellationToken ct)
        {
            await choices.RequireEnabledAsync(NoaaExtensions.Registration, ct);
            return await provider.ReadAlertsAsync(latitude, longitude, ct);
        }
    }
}
