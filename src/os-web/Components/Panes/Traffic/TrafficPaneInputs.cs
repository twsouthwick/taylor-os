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
/// Adapts the user's saved cameras and every registered camera catalog and snapshot reader to the Settings tab and the Traffic
/// pane. Each saved camera's <see cref="SavedTrafficCamera.Source"/> selects its catalog and snapshot reader by provider ID.
/// Settings reads saved cameras and cached catalog status; searching, browsing and current snapshots use the providers. Reads
/// combine every source the owner can use, each checked on its own, so one disabled or failing source doesn't block the others.
/// </summary>
internal sealed class TrafficPaneSource(ITayOsUser owner, IReadOnlyList<ITrafficCameraCatalog> catalogs,
    IReadOnlyList<ITrafficSnapshotReader> readers) : ITrafficSettingsInputs, ITrafficPaneInputs
{
    internal static void Attach(ITayOsUser user, IServiceProvider services)
    {
        if (user.Features.Get<ITrafficCameras>() is null)
            return;
        var source = new TrafficPaneSource(user, Distinct(services.GetServices<ITrafficCameraCatalog>(), catalog => catalog.Provider),
            Distinct(services.GetServices<ITrafficSnapshotReader>(), reader => reader.Provider));
        user.Features.Set<ITrafficSettingsInputs>(source);
        user.Features.Set<ITrafficPaneInputs>(source);
    }

    private static IReadOnlyList<T> Distinct<T>(IEnumerable<T> registered, Func<T, IntegrationProvider> provider) =>
        [.. registered.DistinctBy(item => provider(item).Id, StringComparer.Ordinal)];

    async Task<TrafficPaneData> ITrafficPaneInputs.ReadAsync(CancellationToken ct)
    {
        var saved = await owner.TrafficCameras.ListAsync(ct);
        var sources = await SourcesAsync(readers.Select(reader => reader.Provider), _ => false, ct);
        var enabled = sources.Where(source => source.Enabled).Select(source => source.Id).ToHashSet(StringComparer.Ordinal);
        if (enabled.Count == 0)
            return new(sources, []);

        var cameras = await Task.WhenAll(saved.Where(camera => !camera.ResumeRequired)
            .Select(camera => (Camera: camera, Reader: Reader(camera.Source)))
            .Where(entry => entry.Reader is null || enabled.Contains(entry.Reader.Provider.Id))
            .Select(async entry => entry.Reader is { } reader
                ? new TrafficCameraSnapshot(entry.Camera.Id, entry.Camera.Name, await ReadSnapshotAsync(reader, entry.Camera.CameraId, ct))
                    { SourceName = reader.Provider.DisplayName, Credit = reader.Credit }
                : new TrafficCameraSnapshot(entry.Camera.Id, entry.Camera.Name, TrafficSnapshot.Unavailable)));
        return new(sources, cameras);
    }

    private async Task<TrafficSnapshot> ReadSnapshotAsync(ITrafficSnapshotReader reader, string cameraId, CancellationToken ct)
    {
        try
        {
            return await reader.ReadAsync(owner, cameraId, ct);
        }
        catch (ProviderDisabledException)
        {
            return TrafficSnapshot.Unavailable;
        }
    }

    public async Task<TrafficSettingsData> ReadAsync(CancellationToken ct)
    {
        var saved = await owner.TrafficCameras.ListAsync(ct);
        var sources = await SourcesAsync(catalogs.Select(catalog => catalog.Provider),
            id => Catalog(id)?.SupportsBrowsing == true, ct);
        bool? nearbyResorts = owner.Features.Get<IUserSkiResorts>() is not null && owner.Features.Get<ITrafficPreferences>() is { } preferences
            ? await preferences.ReadNearbyResortCamerasAsync(ct) : null;
        return new(sources, [.. saved.Select(camera =>
        {
            var source = sources.FirstOrDefault(source => source.Id == camera.Source);
            return new TrafficCameraRow(camera.Id, camera.Source, camera.CameraId, camera.Name,
                source is { Enabled: true } && !camera.ResumeRequired && Catalog(camera.Source)!.IsListedInCache(camera.CameraId) == false)
                { ResumeRequired = camera.ResumeRequired, SourceName = source?.Name };
        })]) { NearbyResortCameras = nearbyResorts };
    }

    private async Task<IReadOnlyList<TrafficSource>> SourcesAsync(IEnumerable<IntegrationProvider> providers,
        Func<string, bool> supportsBrowsing, CancellationToken ct)
    {
        List<TrafficSource> sources = [];
        foreach (var provider in providers)
            sources.Add(new(provider.Id, provider.DisplayName, await owner.Providers.IsEnabledAsync(provider.Id, ct))
                { SupportsBrowsing = supportsBrowsing(provider.Id) });
        return sources;
    }

    public Task<TrafficResults<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct) =>
        CombineAsync(async (catalog, token) => Tag(catalog, await catalog.SearchAsync(owner, query, token)), ct);

    public Task<TrafficResults<TrafficCameraGroup>> ListGroupsAsync(CancellationToken ct) =>
        CombineAsync<TrafficCameraGroup>(async (catalog, token) => catalog.SupportsBrowsing
            ? [.. (await catalog.ListGroupsAsync(owner, token)).Select(group =>
                group with { Id = TrafficCameraKeys.Of(catalog.Provider.Id, group.Id) })]
            : [], ct, label: (catalog, group) => group with { Name = $"{group.Name} · {catalog.Provider.DisplayName}" });

    public async Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(string groupId, CancellationToken ct)
    {
        if (!TrafficCameraKeys.TrySplit(groupId, out var source, out var id) || Catalog(source) is not { } catalog)
            return [];
        return Tag(catalog, await catalog.ListGroupAsync(owner, id, ct));
    }

    public Task<TrafficResults<TrafficCameraListing>> ListLocatedAsync(CancellationToken ct) =>
        CombineAsync(async (catalog, token) => Tag(catalog, await catalog.ListLocatedAsync(owner, token)), ct);

    public async Task<TrafficResults<TrafficNearbyPlace>> ListNearbyAsync(CancellationToken ct)
    {
        await RequireAnyEnabledAsync(ct);
        if (owner.Features.Get<IUserWeatherPlaces>() is null)
            return TrafficResults<TrafficNearbyPlace>.Empty;

        var places = (await owner.WeatherPlaces.ListAsync(ct))
            .Select(place => (Place: place, Location: new TrafficCameraLocation(place.Latitude, place.Longitude)))
            .Where(entry => entry.Location.IsValid)
            .ToArray();
        if (places.Length == 0)
            return TrafficResults<TrafficNearbyPlace>.Empty;

        var located = await ListLocatedAsync(ct);
        var cameras = located.Items
            .Where(camera => camera.Location is { IsValid: true })
            .Select(camera => (Camera: camera, Location: camera.Location.GetValueOrDefault()))
            .ToArray();
        return new([.. places.Select(entry => new TrafficNearbyPlace(entry.Place.Id, entry.Place.Name,
            [.. cameras.Select(camera => new TrafficNearbyCamera(camera.Camera, entry.Location.DistanceInKilometers(camera.Location)))
                .Where(camera => camera.DistanceKm <= TrafficNearbyPlace.RadiusKm)
                .OrderBy(camera => camera.DistanceKm)
                .Take(TrafficNearbyPlace.MaxCameras)]))], located.Unavailable);
    }

    /// <summary>
    /// Reads every enabled catalog at once and combines their results in registration order. A catalog that fails is named
    /// in the result; only when none can be read does the read fail. <paramref name="label"/> marks items when more than one
    /// catalog returned some.
    /// </summary>
    private async Task<TrafficResults<T>> CombineAsync<T>(Func<ITrafficCameraCatalog, CancellationToken, Task<IReadOnlyList<T>>> read,
        CancellationToken ct, Func<ITrafficCameraCatalog, T, T>? label = null)
    {
        var enabled = await RequireAnyEnabledAsync(ct);
        var reads = await Task.WhenAll(enabled.Select(async catalog =>
        {
            try
            {
                return (Catalog: catalog, Items: await read(catalog, ct), Failed: false);
            }
            catch (Exception ex) when (ex is TrafficCatalogUnavailableException or ProviderDisabledException
                && !ct.IsCancellationRequested)
            {
                return (Catalog: catalog, Items: (IReadOnlyList<T>)[], Failed: true);
            }
        }));
        if (reads.All(entry => entry.Failed))
            throw new TrafficCatalogUnavailableException();

        var labelled = label is not null && reads.Count(entry => entry.Items.Count > 0) > 1;
        return new([.. reads.SelectMany(entry => labelled ? entry.Items.Select(item => label!(entry.Catalog, item)) : entry.Items)],
            [.. reads.Where(entry => entry.Failed).Select(entry => entry.Catalog.Provider.DisplayName)]);
    }

    /// <summary>The catalogs the owner can use, or <see cref="ProviderDisabledException"/> when there are none.</summary>
    private async Task<IReadOnlyList<ITrafficCameraCatalog>> RequireAnyEnabledAsync(CancellationToken ct)
    {
        if (catalogs.Count == 0)
            throw new TrafficCatalogUnavailableException();
        List<ITrafficCameraCatalog> enabled = [];
        foreach (var catalog in catalogs)
        {
            if (await owner.Providers.IsEnabledAsync(catalog.Provider.Id, ct))
                enabled.Add(catalog);
        }
        return enabled.Count > 0 ? enabled : throw new ProviderDisabledException(catalogs[0].Provider.DisplayName);
    }

    private static IReadOnlyList<TrafficCameraListing> Tag(ITrafficCameraCatalog catalog, IReadOnlyList<TrafficCameraListing> cameras) =>
        [.. cameras.Select(camera => camera with { Source = catalog.Provider.Id })];

    private ITrafficCameraCatalog? Catalog(string source) =>
        catalogs.FirstOrDefault(catalog => string.Equals(catalog.Provider.Id, source, StringComparison.Ordinal));

    private ITrafficSnapshotReader? Reader(string source) =>
        readers.FirstOrDefault(reader => string.Equals(reader.Provider.Id, source, StringComparison.Ordinal));

    public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(TrafficCameraListing camera, CancellationToken ct) =>
        owner.TrafficCameras.AddAsync((Catalog(camera.Source) ?? throw new TrafficCatalogUnavailableException()).Provider.Id,
            camera with { Source = "" }, ct);

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => owner.TrafficCameras.RemoveAsync(id, ct);

    public Task<bool> ResumeAsync(long id, CancellationToken ct) => owner.TrafficCameras.ResumeAsync(id, ct);

    public Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct) =>
        owner.TrafficPreferences.SetNearbyResortCamerasAsync(show, ct);
}
