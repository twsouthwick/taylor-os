using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.TripCheck;

public static class TripCheckExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds ODOT TripCheck as an opt-in traffic camera source requiring a host API key.</summary>
        public ITayOsBuilder AddTripCheck()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(TripCheckCameraCatalog)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<TripCheckCameraCatalog>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficCameraCatalog, TripCheckCameraCatalog>(
                provider => provider.GetRequiredService<TripCheckCameraCatalog>()));
            services.AddHttpClient(TripCheckCameraCatalog.Client, client =>
                {
                    client.Timeout = TripCheckCameraCatalog.FetchTimeout;
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/xml");
                })
                .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
                .RemoveAllLoggers();

            services.TryAddSingleton<TripCheckSnapshotCache>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficSnapshotReader, TripCheckSnapshotReader>());
            services.AddHttpClient(TripCheckSnapshotCache.Client, client =>
                {
                    client.Timeout = TripCheckSnapshotCache.Options.FetchTimeout;
                    client.MaxResponseContentBufferSize = TripCheckSnapshotCache.Options.MaxImageBytes;
                })
                .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
                .RemoveAllLoggers();

            return builder.AddCachedImageReader<TripCheckSnapshotImages>()
                .AddKeyedIntegrationProvider(TripCheckCameraCatalog.Registration);
        }
    }
}
