using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;

namespace TayOs.Weather.Noaa;

public static class NoaaExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds official National Weather Service alerts as the <see cref="IAlertProvider"/> and NOAA/NWS MRMS radar as the
        /// <see cref="IRadarProvider"/>.
        /// </summary>
        public ITayOsBuilder AddNoaa()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(IAlertProvider)
                && service.ImplementationType == typeof(NwsAlertProvider)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<RadarImageCache>();
            services.TryAddSingleton<IRadarImageReader>(provider => provider.GetRequiredService<RadarImageCache>());
            services.TryAddSingleton<IRadarProvider, NoaaRadarProvider>();
            services.TryAddSingleton<IAlertProvider, NwsAlertProvider>();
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
            return builder;
        }
    }
}
