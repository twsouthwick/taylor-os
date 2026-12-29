using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Ibi511;

internal static class Ibi511Registration
{
    /// <summary>Registers one keyed 511 camera source and its HTTP clients once.</summary>
    internal static ITayOsBuilder Add<T>(ITayOsBuilder builder, IntegrationProvider registration) where T : Ibi511Source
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
