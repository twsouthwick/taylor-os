using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Mountains;
using TayOs.Services;
using TayOs.Traffic;
using TayOs.Weather;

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
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, TrafficConnections>());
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
/// pane. Settings reads saved cameras and cached catalog status; searching, browsing and current snapshots use the provider.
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

        var cameras = await Task.WhenAll(saved.Where(camera => !camera.ResumeRequired).Select(async camera => new TrafficCameraSnapshot(camera.Id, camera.Name,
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
        bool? nearbyResorts = owner.Features.Get<IUserSkiResorts>() is not null && owner.Features.Get<ITrafficPreferences>() is { } preferences
            ? await preferences.ReadNearbyResortCamerasAsync(ct) : null;
        return new(catalog?.Provider.DisplayName, enabled, [.. saved.Select(camera =>
        {
            var fromCatalog = camera.Source == catalog?.Provider.Id;
            return new TrafficCameraRow(camera.Id, fromCatalog ? camera.CameraId : null, camera.Name,
                enabled && fromCatalog && !camera.ResumeRequired && catalog!.IsListedInCache(camera.CameraId) == false)
                { ResumeRequired = camera.ResumeRequired };
        })]) { SupportsBrowsing = catalog?.SupportsBrowsing == true, NearbyResortCameras = nearbyResorts };
    }

    public Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct) =>
        (catalog ?? throw new TrafficCatalogUnavailableException()).SearchAsync(owner, query, ct);

    public Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(CancellationToken ct) =>
        (catalog ?? throw new TrafficCatalogUnavailableException()).ListGroupsAsync(owner, ct);

    public Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(string groupId, CancellationToken ct) =>
        (catalog ?? throw new TrafficCatalogUnavailableException()).ListGroupAsync(owner, groupId, ct);

    public async Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(CancellationToken ct) =>
        await (await RequireEnabledCatalogAsync(ct)).ListLocatedAsync(owner, ct);

    public async Task<IReadOnlyList<TrafficNearbyPlace>> ListNearbyAsync(CancellationToken ct)
    {
        var enabledCatalog = await RequireEnabledCatalogAsync(ct);
        if (owner.Features.Get<IUserWeatherPlaces>() is null)
            return [];

        var places = (await owner.WeatherPlaces.ListAsync(ct))
            .Select(place => (Place: place, Location: new TrafficCameraLocation(place.Latitude, place.Longitude)))
            .Where(entry => entry.Location.IsValid)
            .ToArray();
        if (places.Length == 0)
            return [];

        var located = (await enabledCatalog.ListLocatedAsync(owner, ct))
            .Where(camera => camera.Location is { IsValid: true })
            .Select(camera => (Camera: camera, Location: camera.Location.GetValueOrDefault()))
            .ToArray();
        return [.. places.Select(entry => new TrafficNearbyPlace(entry.Place.Id, entry.Place.Name,
            [.. located.Select(camera => new TrafficNearbyCamera(camera.Camera, entry.Location.DistanceInKilometers(camera.Location)))
                .Where(camera => camera.DistanceKm <= TrafficNearbyPlace.RadiusKm)
                .OrderBy(camera => camera.DistanceKm)
                .Take(TrafficNearbyPlace.MaxCameras)]))];
    }

    private async Task<ITrafficCameraCatalog> RequireEnabledCatalogAsync(CancellationToken ct)
    {
        var registered = catalog ?? throw new TrafficCatalogUnavailableException();
        await owner.Providers.RequireEnabledAsync(registered.Provider, ct);
        return registered;
    }

    public Task<AddTrafficCameraResult> AddAsync(TrafficCameraListing camera, CancellationToken ct) =>
        owner.TrafficCameras.AddAsync((catalog ?? throw new TrafficCatalogUnavailableException()).Provider.Id, camera, ct);

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => owner.TrafficCameras.RemoveAsync(id, ct);

    public Task<bool> ResumeAsync(long id, CancellationToken ct) => owner.TrafficCameras.ResumeAsync(id, ct);

    public Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct) =>
        owner.TrafficPreferences.SetNearbyResortCamerasAsync(show, ct);
}
