using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.DriveBC;

internal sealed class DriveBCSnapshotCache(IHttpClientFactory clients, TimeProvider clock, ILogger<DriveBCSnapshotCache> logger)
    : IDisposable
{
    internal const string Client = "drivebc-snapshots";
    internal static readonly PublicImageCacheOptions Options =
        new("DriveBC snapshot", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DriveBCCameraCatalog.Host },
            "/traffic/cameras/drivebc/images");

    internal PublicImageCache Images { get; } = new(Options, () => clients.CreateClient(Client), clock, logger);

    public void Dispose() => Images.Dispose();
}

internal sealed class DriveBCSnapshotImages(DriveBCSnapshotCache cache) : ICachedImageReader
{
    public string RoutePrefix => cache.Images.RoutePrefix;
    public CachedImage? Read(Guid key) => cache.Images.Read(key);
}

internal sealed class DriveBCSnapshotReader(DriveBCCameraCatalog catalog, DriveBCSnapshotCache cache)
    : ITrafficSnapshotReader
{
    public IntegrationProvider Provider => DriveBCCameraCatalog.Registration;
    public TrafficImageCredit Credit { get; } =
        new("Images courtesy of DriveBC, Government of British Columbia", new(DriveBCCameraCatalog.Origin))
        {
            LicenseLink = new("https://www2.gov.bc.ca/gov/content/data/policy-standards/data-policies/open-data/open-government-licence-bc"),
        };

    public async Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        if (user.Features.Get<ITrafficCameras>() is not { } cameras || !await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        return await ReadCatalogImageAsync(cameraId, () => IsActiveAsync(cameras), ct);

        async Task<bool> IsActiveAsync(ITrafficCameras owned) => (await owned.ListAsync(ct)).Any(camera =>
            camera.Source == Provider.Id && camera.CameraId == cameraId && !camera.ResumeRequired);
    }

    /// <summary>Reads any camera the catalog lists, for the Traffic module's nearby cameras; the image host is still fixed.</summary>
    public async Task<TrafficSnapshot> ReadListedAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        return await ReadCatalogImageAsync(cameraId, null, ct);
    }

    private async Task<TrafficSnapshot> ReadCatalogImageAsync(string cameraId, Func<Task<bool>>? stillAllowed, CancellationToken ct)
    {
        DriveBCCamera? listed;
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
        if (stillAllowed is not null && !await stillAllowed())
            return TrafficSnapshot.Unavailable;

        var snapshot = TrafficSnapshot.Unavailable;
        if (listed.Available)
        {
            var image = new Uri($"{DriveBCCameraCatalog.Origin}/images/{listed.Listing.CameraId}.jpg");
            if (await cache.Images.ReadAsync(image, ct) is { } read)
                snapshot = new(TrafficSnapshotState.Available, read.Url, read.LastModified);
        }
        return snapshot with { Caption = listed.Caption, AdditionalCredit = listed.Credit };
    }
}
