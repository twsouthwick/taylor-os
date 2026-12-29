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
        public ITayOsBuilder AddIbi511() => AddSource<UdotTraffic>(AddSource<Idaho511>(builder, Idaho511.Registration), UdotTraffic.Registration);
    }

    private static ITayOsBuilder AddSource<T>(ITayOsBuilder builder, IntegrationProvider registration) where T : Ibi511Source
    {
        var services = builder.Builder.Services;
        if (services.Any(service => service.ServiceType == typeof(T)))
            return builder;

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(Ibi511Source.CatalogClient(registration.Id))
            .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
            .RemoveAllLoggers();
        services.AddHttpClient(Ibi511Source.SnapshotClient(registration.Id))
            .ConfigurePrimaryHttpMessageHandler(PublicImageCache.CreateHandler)
            .RemoveAllLoggers();

        services.TryAddSingleton<T>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficCameraCatalog, T>(s => s.GetRequiredService<T>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITrafficSnapshotReader, T>(s => s.GetRequiredService<T>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICachedImageReader, T>(s => s.GetRequiredService<T>()));
        return builder.AddKeyedIntegrationProvider(registration);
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
