using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

internal static class TrafficPaneInputs
{
    /// <summary>Adds the Traffic cameras Settings tab when the Traffic module is registered.</summary>
    internal static IServiceCollection AddTrafficPaneInputs(this IServiceCollection services)
    {
        var module = typeof(TrafficModule).Assembly;
        if (!services.Any(service => service.ServiceType.Assembly == module))
            return services;
        return services.AddSettingsSection<TrafficCamerasSection>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            TrafficPaneSource.Attach(context.Host, context.Services);
        }
    }
}

/// <summary>
/// Adapts the user's saved cameras and the registered camera catalog to the Settings tab. The catalog is read only while the
/// owner has enabled its provider; when no catalog is registered the tab shows the provider as off.
/// </summary>
internal sealed class TrafficPaneSource(ITayOsUser owner, ITrafficCameraCatalog? catalog) : ITrafficSettingsInputs
{
    internal static void Attach(ITayOsUser user, IServiceProvider services)
    {
        if (user.Features.Get<ITrafficCameras>() is not null)
            user.Features.Set<ITrafficSettingsInputs>(new TrafficPaneSource(user, services.GetService<ITrafficCameraCatalog>()));
    }

    public async Task<TrafficSettingsData> ReadAsync(CancellationToken ct)
    {
        var saved = await owner.TrafficCameras.ListAsync(ct);
        var enabled = catalog is not null && await owner.Providers.IsEnabledAsync(catalog.Provider.Id, ct);
        var listed = enabled ? await ReadListedAsync(saved, ct) : null;
        return new(catalog?.Provider.DisplayName, enabled, [.. saved.Select(camera =>
        {
            var fromCatalog = camera.Source == catalog?.Provider.Id;
            return new TrafficCameraRow(camera.Id, fromCatalog ? camera.CameraId : null, camera.Name,
                fromCatalog && listed is not null && !listed.Contains(camera.CameraId));
        })]);
    }

    /// <summary>The catalog's saved camera IDs it still lists, or null when the catalog can't be read.</summary>
    private async Task<HashSet<string>?> ReadListedAsync(IReadOnlyList<SavedTrafficCamera> saved, CancellationToken ct)
    {
        var listed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var camera in saved.Where(camera => camera.Source == catalog!.Provider.Id))
            {
                if (await catalog!.FindAsync(owner, camera.CameraId, ct) is not null)
                    listed.Add(camera.CameraId);
            }
        }
        catch (Exception ex) when (ex is TrafficCatalogUnavailableException or ProviderDisabledException)
        {
            return null;
        }
        return listed;
    }

    public Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct) =>
        (catalog ?? throw new TrafficCatalogUnavailableException()).SearchAsync(owner, query, ct);

    public Task<AddTrafficCameraResult> AddAsync(TrafficCameraListing camera, CancellationToken ct) =>
        owner.TrafficCameras.AddAsync((catalog ?? throw new TrafficCatalogUnavailableException()).Provider.Id, camera, ct);

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => owner.TrafficCameras.RemoveAsync(id, ct);
}
