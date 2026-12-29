using Microsoft.Extensions.DependencyInjection;
using TayOs.Mountains;
using TayOs.Services;

namespace TayOs.Traffic;

/// <summary>
/// Binds <see cref="INearbyTrafficCameras"/> on each saved ski resort when a camera catalog is registered. It reads nothing
/// while binding; the owner's nearby-cameras choice and enabled catalogs are checked when the cameras are read.
/// </summary>
internal sealed class NearbyTrafficCamerasLink : IFeatureProvider<ISkiResortFeatureContext>
{
    public ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var resort = context.Host;
        var location = new TrafficCameraLocation(resort.Latitude, resort.Longitude);
        var catalogs = context.Services.GetServices<ITrafficCameraCatalog>()
            .DistinctBy(catalog => catalog.Provider.Id, StringComparer.Ordinal).ToArray();
        if (location.IsValid && catalogs.Length > 0)
            resort.Features.Set<INearbyTrafficCameras>(new NearbyTrafficCameras(context.User, location, catalogs,
                [.. context.Services.GetServices<ITrafficSnapshotReader>()]));
        return next();
    }
}

internal sealed class NearbyTrafficCameras(ITayOsUser user, TrafficCameraLocation place,
    IReadOnlyList<ITrafficCameraCatalog> catalogs, IReadOnlyList<ITrafficSnapshotReader> readers) : INearbyTrafficCameras
{
    public async Task<NearbyTrafficCameraList> ReadAsync(CancellationToken ct)
    {
        if (user.Features.Get<ITrafficPreferences>() is not { } preferences
            || !await preferences.ReadNearbyResortCamerasAsync(ct))
            return NearbyTrafficCameraList.TurnedOff;

        var enabled = new List<ITrafficCameraCatalog>();
        foreach (var catalog in catalogs)
            if (await user.Providers.IsEnabledAsync(catalog.Provider.Id, ct))
                enabled.Add(catalog);
        if (enabled.Count == 0)
            return NearbyTrafficCameraList.NoSources;

        var listed = await Task.WhenAll(enabled.Select(ListAsync));
        var nearest = listed.Where(cameras => cameras is not null).SelectMany(cameras => cameras!)
            .OrderBy(camera => camera.DistanceKm)
            .ThenBy(camera => camera.Catalog.Provider.Id, StringComparer.Ordinal)
            .ThenBy(camera => camera.Camera.CameraId, StringComparer.Ordinal)
            .Take(INearbyTrafficCameras.MaxCameras)
            .ToArray();
        var cameras = await Task.WhenAll(nearest.Select(ReadSnapshotAsync));
        return new(cameras, enabled.Count, listed.Count(cameras => cameras is null));

        async Task<IReadOnlyList<Candidate>?> ListAsync(ITrafficCameraCatalog catalog)
        {
            try
            {
                return [.. (await catalog.ListLocatedAsync(user, ct))
                    .Where(camera => camera.IsValid && camera.Location is { IsValid: true })
                    .Select(camera => new Candidate(catalog, camera, place.DistanceInKilometers(camera.Location!.Value)))
                    .Where(camera => camera.DistanceKm <= INearbyTrafficCameras.RadiusKm)];
            }
            catch (Exception ex) when (ex is TrafficCatalogUnavailableException or ProviderDisabledException)
            {
                return null;
            }
        }

        async Task<NearbyTrafficCamera> ReadSnapshotAsync(Candidate candidate)
        {
            var provider = candidate.Catalog.Provider;
            var reader = readers.FirstOrDefault(reader => reader.Provider.Id == provider.Id);
            var snapshot = TrafficSnapshot.Unavailable;
            if (reader is not null)
            {
                try
                {
                    snapshot = await reader.ReadListedAsync(user, candidate.Camera.CameraId, ct);
                }
                catch (ProviderDisabledException)
                {
                }
            }
            return new(provider.Id, provider.DisplayName, candidate.Camera, candidate.DistanceKm, snapshot, reader?.Credit);
        }
    }

    private sealed record Candidate(ITrafficCameraCatalog Catalog, TrafficCameraListing Camera, double DistanceKm);
}
