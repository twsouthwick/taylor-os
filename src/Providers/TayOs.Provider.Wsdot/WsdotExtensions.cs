using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

public static class WsdotExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds WSDOT's public highway camera catalog as an <see cref="ITrafficCameraCatalog"/>, an opt-in provider. The
        /// catalog is shared across owners, refreshed at most once a day, and lists only cameras whose snapshots WSDOT hosts.
        /// Also adds the <see cref="ITrafficSnapshotReader"/> for saved and nearby cameras, whose validated snapshots the dashboard serves
        /// from a shared cache. Nearby mountain pass conditions are a separate owner opt-in.
        /// </summary>
        public ITayOsBuilder AddWsdot()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(WsdotCameraCatalog)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<WsdotCameraCatalog>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficCameraCatalog, WsdotCameraCatalog>(
                provider => provider.GetRequiredService<WsdotCameraCatalog>()));
            services.AddHttpClient(WsdotCameraCatalog.Client, client =>
                {
                    client.Timeout = WsdotCameraCatalog.FetchTimeout;
                    client.MaxResponseContentBufferSize = WsdotCameraCatalog.MaxFeedBytes;
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/vnd.google-earth.kml+xml, application/xml;q=0.9, text/xml;q=0.8");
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

            services.TryAddSingleton<WsdotSnapshotCache>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficSnapshotReader, WsdotSnapshotReader>());
            services.AddHttpClient(WsdotSnapshotCache.Client, client =>
                {
                    client.Timeout = WsdotSnapshotCache.Options.FetchTimeout;
                    client.MaxResponseContentBufferSize = WsdotSnapshotCache.Options.MaxImageBytes;
                })
                .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
                .RemoveAllLoggers();

            services.TryAddSingleton<WsdotPassFeed>();
            services.AddHttpClient(WsdotPassFeed.Client)
                .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
                .RemoveAllLoggers();

            return builder.AddCachedImageReader<WsdotSnapshotImages>()
                .AddIntegrationProvider(WsdotCameraCatalog.Registration)
                .AddIntegrationProvider(WsdotPassConditionsLink.Registration)
                .AddFeatureProvider<ISkiResortFeatureContext, WsdotPassConditionsLink>();
        }
    }
}
