using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

internal static class TrafficPaneInputs
{
    /// <summary>Adds the Traffic cameras Settings tab and the Traffic pane when the Traffic module is registered.</summary>
    internal static IServiceCollection AddTrafficPaneInputs(this IServiceCollection services)
    {
        var module = typeof(TrafficModule).Assembly;
        if (!services.Any(service => service.ServiceType.Assembly == module))
            return services;
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderGroup, TrafficCamerasSection.Group>());
        return services.AddSettingsSection<TrafficCamerasSection>().AddPaneView<TrafficPaneView>();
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
/// Adapts the user's saved cameras, the registered camera catalog and snapshot reader to the Settings tab and the Traffic
/// pane. The catalog and snapshots are read only while the owner has enabled their provider; when none is registered the
/// tab and pane show the provider as off.
/// </summary>
internal sealed class TrafficPaneSource(ITayOsUser owner, ITrafficCameraCatalog? catalog, ITrafficSnapshotReader? snapshots)
    : ITrafficSettingsInputs, ITrafficPaneInputs
{
    internal static void Attach(ITayOsUser user, IServiceProvider services)
    {
        if (user.Features.Get<ITrafficCameras>() is null)
            return;
        var source = new TrafficPaneSource(user, services.GetService<ITrafficCameraCatalog>(),
            services.GetService<ITrafficSnapshotReader>());
        user.Features.Set<ITrafficSettingsInputs>(source);
        user.Features.Set<ITrafficPaneInputs>(source);
    }

    async Task<TrafficPaneData> ITrafficPaneInputs.ReadAsync(CancellationToken ct)
    {
        var saved = await owner.TrafficCameras.ListAsync(ct);
        if (snapshots is null)
            return new(catalog?.Provider.DisplayName, false, null, []);
        if (!await owner.Providers.IsEnabledAsync(snapshots.Provider.Id, ct))
            return new(snapshots.Provider.DisplayName, false, null, []);

        var cameras = await Task.WhenAll(saved.Select(async camera => new TrafficCameraSnapshot(camera.Id, camera.Name,
            camera.Source == snapshots.Provider.Id ? await ReadSnapshotAsync(camera.CameraId, ct) : TrafficSnapshot.Unavailable)));
        return new(snapshots.Provider.DisplayName, true, snapshots.Credit, cameras);
    }

    private async Task<TrafficSnapshot> ReadSnapshotAsync(string cameraId, CancellationToken ct)
    {
        try
        {
            return await snapshots!.ReadAsync(owner, cameraId, ct);
        }
        catch (ProviderDisabledException)
        {
            return TrafficSnapshot.Unavailable;
        }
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
