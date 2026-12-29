using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.TripCheck;

internal sealed class TripCheckSnapshotCache(IHttpClientFactory clients, TimeProvider clock, ILogger<TripCheckSnapshotCache> logger)
    : IDisposable
{
    internal const string Client = "tripcheck-snapshots";
    internal static readonly PublicImageCacheOptions Options = new("TripCheck snapshot",
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TripCheckCameraCatalog.ImageHost },
        "/traffic/cameras/tripcheck/images");

    internal PublicImageCache Cache { get; } = new(Options, () => clients.CreateClient(Client), clock, logger);

    public void Dispose() => Cache.Dispose();
}

internal sealed class TripCheckSnapshotImages(TripCheckSnapshotCache images) : ICachedImageReader
{
    public string RoutePrefix => images.Cache.RoutePrefix;
    public CachedImage? Read(Guid key) => images.Cache.Read(key);
}

internal sealed class TripCheckSnapshotReader(TripCheckCameraCatalog catalog, TripCheckSnapshotCache images) : ITrafficSnapshotReader
{
    public IntegrationProvider Provider => TripCheckCameraCatalog.Registration;
    public TrafficImageCredit Credit { get; } = new("Camera image provided by ODOT TripCheck", new("https://www.tripcheck.com/"));

    public async Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        if (user.Features.Get<ITrafficCameras>() is not { } cameras || !await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        TripCheckCamera? listed;
        try
        {
            listed = await catalog.FindCameraAsync(cameraId, ct);
        }
        catch (TrafficCatalogUnavailableException)
        {
            return TrafficSnapshot.Unavailable;
        }
        if (listed is null)
            return TrafficSnapshot.NotListed;
        await user.Providers.RequireEnabledAsync(Provider, ct);
        if (!await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        return await images.Cache.ReadAsync(listed.Image, ct) is { } image
            ? new(TrafficSnapshotState.Available, image.Url, image.LastModified)
            : TrafficSnapshot.Unavailable;

        async Task<bool> IsActiveAsync(ITrafficCameras owned) => (await owned.ListAsync(ct)).Any(camera =>
            camera.Source == Provider.Id && camera.CameraId == cameraId && !camera.ResumeRequired);
    }
}
