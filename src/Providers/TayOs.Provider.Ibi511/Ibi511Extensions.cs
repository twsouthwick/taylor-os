using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Ibi511;

public static class Ibi511Extensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds the independently configured Idaho 511 and UDOT Traffic camera sources.</summary>
        public ITayOsBuilder AddIbi511()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(Idaho511)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.AddHttpClient(Ibi511Source.CatalogClient)
                .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
                .RemoveAllLoggers();
            services.AddHttpClient(Ibi511Source.SnapshotClient)
                .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
                .RemoveAllLoggers();

            AddSource<Idaho511>(services);
            AddSource<UdotTraffic>(services);
            return builder.AddKeyedIntegrationProvider(Idaho511.Registration)
                .AddKeyedIntegrationProvider(UdotTraffic.Registration);
        }
    }

    private static void AddSource<T>(IServiceCollection services) where T : Ibi511Source
    {
        services.TryAddSingleton<T>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficCameraCatalog, T>(s => s.GetRequiredService<T>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficSnapshotReader, T>(s => s.GetRequiredService<T>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICachedImageReader, T>(s => s.GetRequiredService<T>()));
    }
}

internal sealed class Idaho511([FromKeyedServices(Idaho511.Id)] ProviderHostKey key, IHttpClientFactory clients, TimeProvider clock,
    ILogger<Idaho511> logger)
    : Ibi511Source(Registration, new("https://511.idaho.gov/"), "Idaho Transportation Department", key, clients, clock, logger)
{
    private const string Id = "idaho-511";
    internal static IntegrationProvider Registration { get; } = CameraProvider(Id, "Idaho 511", "Idaho highway camera snapshots");
}

internal sealed class UdotTraffic([FromKeyedServices(UdotTraffic.Id)] ProviderHostKey key, IHttpClientFactory clients, TimeProvider clock,
    ILogger<UdotTraffic> logger)
    : Ibi511Source(Registration, new("https://www.udottraffic.utah.gov/"), "UDOT", key, clients, clock, logger)
{
    private const string Id = "udot-traffic";
    internal static IntegrationProvider Registration { get; } = CameraProvider(Id, "UDOT Traffic", "Utah highway camera snapshots");
}
