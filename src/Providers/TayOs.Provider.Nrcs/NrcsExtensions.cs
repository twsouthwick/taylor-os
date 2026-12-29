using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Provider.Nrcs;

public static class NrcsExtensions
{
    internal static IntegrationProvider Registration { get; } = new("nrcs", "USDA NRCS SNOTEL")
    {
        Description = "Measured snow depth near saved ski resorts",
        Capabilities = [typeof(ISnowDepthFeature)],
        RequiresSetup = true,
    };

    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds a link that gives saved ski resorts with an active USDA NRCS SNOTEL station within 30 km an
        /// <see cref="ISnowDepthFeature"/> from the keyless AWDB REST API. Owners turn it on under Ski resorts in Connections; until
        /// then it makes no requests for them, and resorts inside SNOTEL's area get an <see cref="ISnowDepthSetup"/> instead.
        /// The station list is shared across owners and read at most once a day; each station's measurements are shared and
        /// read at most hourly.
        /// </summary>
        public ITayOsBuilder AddNrcs()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(SnotelStations)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<SnotelStations>();
            services.TryAddSingleton<SnotelData>();
            services.AddHttpClient(NrcsHttp.Client, client =>
                {
                    client.Timeout = NrcsHttp.FetchTimeout;
                    client.MaxResponseContentBufferSize = SnotelStations.MaxCatalogBytes;
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    UseCookies = false,
                    AllowAutoRedirect = false,
                    ActivityHeadersPropagator = null,
                    AutomaticDecompression = DecompressionMethods.All,
                    ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct),
                })
                .RemoveAllLoggers();
            return builder.AddIntegrationProvider(Registration)
                .AddFeatureProvider<ISkiResortFeatureContext, SnotelLink>();
        }
    }
}
