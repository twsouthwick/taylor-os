using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Traffic;

namespace TayOs.Provider.DriveBC;

public static class DriveBCExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds the opt-in, credential-free DriveBC highway camera catalog and snapshots.</summary>
        public ITayOsBuilder AddDriveBC()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(DriveBCCameraCatalog)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<DriveBCCameraCatalog>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficCameraCatalog, DriveBCCameraCatalog>(
                provider => provider.GetRequiredService<DriveBCCameraCatalog>()));
            services.TryAddSingleton<DriveBCSnapshotCache>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficSnapshotReader, DriveBCSnapshotReader>());
            services.AddHttpClient(DriveBCCameraCatalog.Client, client =>
                {
                    client.Timeout = DriveBCCameraCatalog.FetchTimeout;
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                })
                .ConfigurePrimaryHttpMessageHandler(() =>
                {
                    var handler = PublicImageCache.CreateHandler();
                    handler.AutomaticDecompression = DecompressionMethods.All;
                    return handler;
                })
                .RemoveAllLoggers();
            services.AddHttpClient(DriveBCSnapshotCache.Client, client =>
                {
                    client.Timeout = DriveBCSnapshotCache.Options.FetchTimeout;
                })
                .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
                .RemoveAllLoggers();

            return builder.AddCachedImageReader<DriveBCSnapshotImages>()
                .AddIntegrationProvider(DriveBCCameraCatalog.Registration);
        }
    }
}
