using Microsoft.AspNetCore.Http.Features;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Traffic;

/// <summary>One camera a <see cref="ITrafficCameraCatalog"/> lists. <paramref name="CameraId"/> is the catalog's opaque ID.</summary>
public sealed record TrafficCameraListing(string CameraId, string Name)
{
    public const int MaxIdLength = 64;
    public const int MaxNameLength = 200;

    public bool IsValid => !string.IsNullOrWhiteSpace(CameraId) && CameraId.Length <= MaxIdLength
        && !string.IsNullOrWhiteSpace(Name) && Name.Length <= MaxNameLength;
}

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

/// <summary>The owner's saved traffic cameras, read with <c>user.TrafficCameras</c>.</summary>
public interface ITrafficCameras
{
    const int MaxCameras = 12;

    /// <summary>Published to the owner after a camera is added or removed.</summary>
    static ChangeTopic Changed { get; } = new("traffic.cameras");

    /// <summary>Saved cameras in the order they were added.</summary>
    Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct);

    /// <summary>Saves <paramref name="camera"/> from the catalog whose provider ID is <paramref name="source"/>.</summary>
    Task<AddTrafficCameraResult> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct);

    /// <summary>Removes the saved camera with <paramref name="id"/>, returning whether the owner had saved it.</summary>
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> ResumeAsync(long id, CancellationToken ct);
}

/// <summary>
/// A shared traffic camera catalog, implemented by a provider such as <c>TayOs.Provider.Wsdot</c>. Both reads check the
/// owner's opt-in for <see cref="Provider"/> before reading the catalog.
/// </summary>
public interface ITrafficCameraCatalog
{
    const int MaxResults = 25;
    const int MaxQueryLength = 100;

    /// <summary>The provider the owner opts in to. Its ID is the <see cref="SavedTrafficCamera.Source"/> of the cameras it lists.</summary>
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

    /// <summary>Reports known catalog membership without reading the provider, or null if it isn't known.</summary>
    bool? IsListedInCache(string cameraId) => null;
}

public sealed class TrafficCatalogUnavailableException() : Exception("The traffic camera catalog is temporarily unavailable.");

public static class TrafficCameraUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's saved traffic cameras. Requires the Traffic module.</summary>
        public ITrafficCameras TrafficCameras => user.Features.GetRequiredFeature<ITrafficCameras>();
    }
}
