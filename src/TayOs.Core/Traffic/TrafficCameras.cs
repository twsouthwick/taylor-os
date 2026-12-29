using Microsoft.AspNetCore.Http.Features;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Traffic;

/// <summary>One camera a <see cref="ITrafficCameraCatalog"/> lists. <paramref name="CameraId"/> is the catalog's opaque ID.</summary>
public sealed record TrafficCameraListing(string CameraId, string Name)
{
    public const int MaxIdLength = 64;
    public const int MaxNameLength = 200;

    public TrafficCameraLocation? Location { get; init; }

    /// <summary>
    /// The provider ID of the catalog that listed the camera, set when results from several catalogs are combined. Catalogs
    /// leave it empty.
    /// </summary>
    public string Source { get; init; } = "";

    public bool IsValid => !string.IsNullOrWhiteSpace(CameraId) && CameraId.Length <= MaxIdLength
        && !string.IsNullOrWhiteSpace(Name) && Name.Length <= MaxNameLength;
}

public readonly record struct TrafficCameraLocation(double Latitude, double Longitude)
{
    public bool IsValid => Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;

    public double DistanceInKilometers(TrafficCameraLocation other)
    {
        const double radians = Math.PI / 180;
        const double earthRadiusKm = 6371.0088;
        var latitude = Latitude * radians;
        var otherLatitude = other.Latitude * radians;
        var sinLatitude = Math.Sin((otherLatitude - latitude) / 2);
        var sinLongitude = Math.Sin((other.Longitude - Longitude) * radians / 2);
        var haversine = sinLatitude * sinLatitude + Math.Cos(latitude) * Math.Cos(otherLatitude) * sinLongitude * sinLongitude;
        return 2 * earthRadiusKm * Math.Asin(Math.Sqrt(Math.Clamp(haversine, 0, 1)));
    }
}

/// <summary>A catalog-defined group. Its ID is opaque to callers and unique only within its catalog.</summary>
public sealed record TrafficCameraGroup(string Id, string Name, int Count);

/// <summary>
/// A camera the owner saved. <paramref name="Source"/> is the catalog provider's ID and <paramref name="Name"/> is the
/// camera's name when it was saved.
/// </summary>
public sealed record SavedTrafficCamera(long Id, string Source, string CameraId, string Name)
{
    public const int MaxSourceLength = 64;
    public bool ResumeRequired { get; init; }
}

public enum AddTrafficCameraResult
{
    Added,
    AlreadySaved,
    LimitReached,
}

/// <summary>The owner has saved traffic cameras, including paused ones.</summary>
public sealed class OwnerTrafficCameras
{
    public static OwnerTrafficCameras Instance { get; } = new();
    private OwnerTrafficCameras() { }
}

/// <summary>The owner's saved traffic cameras, read with <c>user.TrafficCameras</c>.</summary>
public interface ITrafficCameras
{
    const int MaxCameras = 12;

    /// <summary>Published to the owner after a camera is added or removed.</summary>
    static ChangeTopic Changed { get; } = new("traffic.cameras");

    /// <summary>Saved cameras in the order they were added.</summary>
    Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct);

    /// <summary>Saves <paramref name="camera"/> from the catalog whose provider ID is <paramref name="source"/>.</summary>
    Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct);

    /// <summary>Removes the saved camera with <paramref name="id"/>, returning whether the owner had saved it.</summary>
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> ResumeAsync(long id, CancellationToken ct);
}

/// <summary>
/// A shared traffic camera catalog, one per camera provider, registered with <c>TryAddEnumerable</c>. Reads check the
/// owner's provider access before dispatch.
/// </summary>
public interface ITrafficCameraCatalog
{
    const int MaxResults = 25;
    const int MaxQueryLength = 100;

    /// <summary>The provider whose ID identifies the <see cref="SavedTrafficCamera.Source"/> of the cameras it lists.</summary>
    IntegrationProvider Provider { get; }

    /// <summary>
    /// Up to <see cref="MaxResults"/> cameras whose names contain the trimmed <paramref name="query"/>, ignoring case. An
    /// empty query matches nothing.
    /// </summary>
    /// <exception cref="ProviderDisabledException">The owner hasn't enabled <see cref="Provider"/>.</exception>
    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(ITayOsUser user, string query, CancellationToken ct);

    /// <summary>The listed camera with <paramref name="cameraId"/>, or null when the catalog doesn't list it.</summary>
    /// <exception cref="ProviderDisabledException">The owner hasn't enabled <see cref="Provider"/>.</exception>
    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    Task<TrafficCameraListing?> FindAsync(ITayOsUser user, string cameraId, CancellationToken ct);

    /// <summary>Whether the catalog can be browsed, without reading the provider.</summary>
    bool SupportsBrowsing => false;

    /// <summary>Nonempty groups in provider-defined order, or no groups if browsing isn't supported.</summary>
    /// <exception cref="ProviderDisabledException">The provider isn't available to this owner.</exception>
    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(ITayOsUser user, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TrafficCameraGroup>>([]);

    /// <summary>All cameras in the requested group in catalog order, or no cameras for an unknown group.</summary>
    /// <exception cref="ProviderDisabledException">The provider isn't available to this owner.</exception>
    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(ITayOsUser user, string groupId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TrafficCameraListing>>([]);

    /// <summary>All listed cameras with known coordinates, or no results when the catalog doesn't publish locations.</summary>
    /// <exception cref="ProviderDisabledException">The provider isn't available to this owner.</exception>
    /// <exception cref="TrafficCatalogUnavailableException">The catalog or its published locations can't be read.</exception>
    Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(ITayOsUser user, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TrafficCameraListing>>([]);

    /// <summary>Reports known catalog membership without reading the provider, or null if it isn't known.</summary>
    bool? IsListedInCache(string cameraId) => null;
}

/// <summary>The owner's Traffic choices, read with <c>user.TrafficPreferences</c>.</summary>
public interface ITrafficPreferences
{
    /// <summary>Published to the owner after a Traffic choice changes.</summary>
    static ChangeTopic Changed { get; } = new("traffic.preferences");

    /// <summary>
    /// Whether the owner has turned on traffic cameras near their saved ski resorts. It's off until they turn it on, and
    /// while it's off no camera catalog or snapshot is read for those resorts.
    /// </summary>
    Task<bool> ReadNearbyResortCamerasAsync(CancellationToken ct);

    Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct);
}

public sealed class TrafficCatalogUnavailableException() : Exception("The traffic camera catalog is temporarily unavailable.");

public static class TrafficCameraUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's saved traffic cameras. Requires the Traffic module.</summary>
        public ITrafficCameras TrafficCameras => user.Features.GetRequiredFeature<ITrafficCameras>();

        /// <summary>The user's Traffic choices. Requires the Traffic module.</summary>
        public ITrafficPreferences TrafficPreferences => user.Features.GetRequiredFeature<ITrafficPreferences>();
    }
}
