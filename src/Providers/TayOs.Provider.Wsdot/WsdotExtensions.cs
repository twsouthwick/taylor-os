using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

public static class WsdotExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds WSDOT's public highway camera catalog as the <see cref="ITrafficCameraCatalog"/>, an opt-in provider. The
        /// catalog is shared across owners, refreshed at most once a day, and lists only cameras whose snapshots WSDOT hosts.
        /// </summary>
        public ITayOsBuilder AddWsdot()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(WsdotCameraCatalog)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<WsdotCameraCatalog>();
            services.TryAddSingleton<ITrafficCameraCatalog>(provider => provider.GetRequiredService<WsdotCameraCatalog>());
            services.AddHttpClient(WsdotCameraCatalog.Client, client =>
                {
                    client.Timeout = WsdotCameraCatalog.FetchTimeout;
                    client.MaxResponseContentBufferSize = WsdotCameraCatalog.MaxFeedBytes;
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/xml;q=0.9, text/xml;q=0.8");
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
            return builder.AddIntegrationProvider(WsdotCameraCatalog.Registration);
        }
    }
}
