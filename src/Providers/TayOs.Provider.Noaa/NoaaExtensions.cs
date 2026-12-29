using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Provider.Noaa;

public static class NoaaExtensions
{
    internal static IntegrationProvider Registration { get; } = new("noaa", "NOAA / National Weather Service")
    {
        Description = "Alerts and radar for US places, and snowfall forecasts for covered ski resorts.",
        Capabilities = [typeof(IAlertFeature), typeof(IRadarFeature), typeof(ISnowForecastFeature)],
        RequiresSetup = true
    };

    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds links that give saved places inside NOAA/NWS coverage an <see cref="IAlertFeature"/> for official National
        /// Weather Service alerts and an <see cref="IRadarFeature"/> for NOAA/NWS MRMS radar. Places outside it get neither.
        /// </summary>
        public ITayOsBuilder AddNoaa()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(NwsAlertProvider)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<RadarImageCache>();
            services.TryAddSingleton<IRadarImageReader>(provider => provider.GetRequiredService<RadarImageCache>());
            services.TryAddSingleton<NoaaRadarProvider>();
            services.TryAddSingleton<NwsAlertProvider>();
            services.TryAddSingleton<NwsSnowForecast>();
            WeatherHttp.AddClient(services, NoaaRadarProvider.RadarClient, "Weather:RadarUrl", NoaaRadarProvider.MaxImageBytes);
            WeatherHttp.AddClient(services, NwsAlertProvider.AlertsClient, "Weather:AlertsUrl", 1024 * 1024);
            // The NWS API requires a User-Agent that identifies the application. It names the deployment, never the user.
            services.AddHttpClient(NwsAlertProvider.AlertsClient, (provider, client) =>
            {
                var agent = provider.GetRequiredService<IConfiguration>()["Weather:AlertsUserAgent"];
                if (string.IsNullOrWhiteSpace(agent) || !client.DefaultRequestHeaders.UserAgent.TryParseAdd(agent))
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(NwsAlertProvider.DefaultUserAgent);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/geo+json");
            });
            return builder.AddIntegrationProvider(Registration)
                .AddFeatureProvider<IWeatherPlaceFeatureContext, NoaaRadarLink>()
                .AddFeatureProvider<IWeatherPlaceFeatureContext, NwsAlertLink>()
                .AddFeatureProvider<ISkiResortFeatureContext, NwsSnowLink>();
        }
    }
}
