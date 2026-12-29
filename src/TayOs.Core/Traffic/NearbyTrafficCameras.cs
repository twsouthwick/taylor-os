namespace TayOs.Traffic;

/// <summary>
/// The traffic cameras near a saved place, such as a ski resort, that the Traffic module binds on the place's host. Binding
/// reads nothing; <see cref="ReadAsync"/> reads the catalogs and snapshots, so call it only while the cameras are shown.
/// </summary>
public interface INearbyTrafficCameras
{
    const double RadiusKm = 25;
    const int MaxCameras = 4;

    /// <summary>
    /// Up to <see cref="MaxCameras"/> located cameras within <see cref="RadiusKm"/>, nearest first, from every camera
    /// catalog the owner has enabled, each with its current snapshot. Cameras without a location are skipped, and a catalog
    /// that can't be read is counted in <see cref="NearbyTrafficCameraList.UnavailableSources"/>.
    /// </summary>
    Task<NearbyTrafficCameraList> ReadAsync(CancellationToken ct);
}

/// <summary>
/// The nearby cameras. <paramref name="EnabledSources"/> is how many camera catalogs the owner has enabled and
/// <paramref name="UnavailableSources"/> how many of those couldn't be read.
/// </summary>
public sealed record NearbyTrafficCameraList(IReadOnlyList<NearbyTrafficCamera> Cameras, int EnabledSources, int UnavailableSources)
{
    public static NearbyTrafficCameraList NoSources { get; } = new([], 0, 0);
}

/// <summary>
/// A camera near the place. <paramref name="SourceName"/> names the catalog's provider; <paramref name="Credit"/> is its
/// snapshot attribution, or null when no snapshot reader serves that catalog.
/// </summary>
public sealed record NearbyTrafficCamera(string Source, string SourceName, TrafficCameraListing Camera, double DistanceKm,
    TrafficSnapshot Snapshot, TrafficImageCredit? Credit);
