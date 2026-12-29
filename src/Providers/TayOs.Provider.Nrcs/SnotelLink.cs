using TayOs.Mountains;
using TayOs.Services;

namespace TayOs.Provider.Nrcs;

/// <summary>
/// Binds SNOTEL snow depth to resorts with an active station in range. The shared station list is read only for owners who
/// have turned the provider on; when it can't be read, the resort is built without the feature. For other owners, resorts
/// inside SNOTEL's area get an <see cref="ISnowDepthSetup"/> and nothing is requested.
/// </summary>
internal sealed class SnotelLink(SnotelStations stations, SnotelData data) : IFeatureProvider<ISkiResortFeatureContext>
{
    internal const string Attribution = "USDA NRCS SNOTEL";

    public async ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var resort = context.Host;
        if (!SnotelStations.MightCover(resort.Latitude, resort.Longitude))
        {
            await next();
            return;
        }
        if (!await context.User.Providers.IsEnabledAsync(NrcsExtensions.Registration.Id, ct))
            resort.Features.Set<ISnowDepthSetup>(Setup.Instance);
        else if (await stations.ReadAsync(ct) is { } list
            && SnotelStations.Nearest(list, resort.Latitude, resort.Longitude, resort.Elevation) is { } match)
            resort.Features.Set<ISnowDepthFeature>(new SnowDepth(data, context.User.Providers, match));
        await next();
    }

    private sealed class Setup : ISnowDepthSetup
    {
        public static Setup Instance { get; } = new();
        public string ProviderId => NrcsExtensions.Registration.Id;
        public string ProviderName => NrcsExtensions.Registration.DisplayName;
    }

    private sealed class SnowDepth(SnotelData data, IUserProviders choices, SnotelMatch match) : ISnowDepthFeature
    {
        public SnowStation Station { get; } = new(match.Station.Name, match.Station.Elevation, match.Distance, match.Station.Link);
        public string Attribution => SnotelLink.Attribution;

        public async Task<SnowDepthReport> ReadSnowDepthAsync(CancellationToken ct)
        {
            await choices.RequireEnabledAsync(NrcsExtensions.Registration, ct);
            return await data.ReadAsync(match.Station, ct);
        }
    }
}
