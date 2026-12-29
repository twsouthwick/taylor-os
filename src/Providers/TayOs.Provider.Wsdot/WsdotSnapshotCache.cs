using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

/// <summary>
/// WSDOT's snapshot cache: the shared <see cref="PublicImageCache"/> limited to <see cref="WsdotCameraCatalog.ImageHost"/>.
/// The snapshots are public and credential-free, so the cache is shared across owners.
/// </summary>
internal sealed class WsdotSnapshotCache(IHttpClientFactory clients, TimeProvider clock, ILogger<WsdotSnapshotCache> logger)
    : IDisposable
{
    internal const string Client = "wsdot-snapshots";
    internal static readonly PublicImageCacheOptions Options =
        new("WSDOT snapshot", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { WsdotCameraCatalog.ImageHost },
            "/traffic/cameras/images");

    internal PublicImageCache Images { get; } =
        new(Options, () => clients.CreateClient(Client), clock, logger);

    /// <summary>The current snapshot at <paramref name="image"/>, or <see cref="TrafficSnapshot.Unavailable"/>.</summary>
    internal async Task<TrafficSnapshot> ReadAsync(Uri image, CancellationToken ct) =>
        await Images.ReadAsync(image, ct) is { } read
            ? new(TrafficSnapshotState.Available, read.Url, read.LastModified)
            : TrafficSnapshot.Unavailable;

    public void Dispose() => Images.Dispose();
}

/// <summary>Serves <see cref="WsdotSnapshotCache"/>'s validated snapshots from its route prefix.</summary>
internal sealed class WsdotSnapshotImages(WsdotSnapshotCache cache) : ICachedImageReader
{
    public string RoutePrefix => cache.Images.RoutePrefix;

    public CachedImage? Read(Guid key) => cache.Images.Read(key);
}

/// <summary>Reads snapshots for the owner's saved WSDOT cameras, resolving each image from the catalog.</summary>
internal sealed class WsdotSnapshotReader(WsdotCameraCatalog catalog, WsdotSnapshotCache cache) : ITrafficSnapshotReader
{
    internal static TrafficImageCredit ImageCredit { get; } =
        new("Camera image provided by WSDOT", new("https://wsdot.com/travel/real-time/traffic-cameras.aspx"));

    public IntegrationProvider Provider => WsdotCameraCatalog.Registration;

    public TrafficImageCredit Credit => ImageCredit;

    public async Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        if (user.Features.Get<ITrafficCameras>() is not { } cameras
            || !await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        WsdotCamera? listed;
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
        if (!await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        return await cache.ReadAsync(listed.Image, ct);

        async Task<bool> IsActiveAsync(ITrafficCameras owned) => (await owned.ListAsync(ct)).Any(camera =>
            camera.Source == Provider.Id && camera.CameraId == cameraId && !camera.ResumeRequired);
    }
}
