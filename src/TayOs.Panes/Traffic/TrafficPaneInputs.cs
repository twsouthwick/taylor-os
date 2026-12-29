using Microsoft.AspNetCore.Components;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

/// <summary>The owner's saved cameras and the camera catalog, for the Traffic cameras Settings tab.</summary>
public interface ITrafficSettingsInputs
{
    /// <summary>
    /// The saved cameras and whether the catalog can be searched, without reading the provider.
    /// </summary>
    Task<TrafficSettingsData> ReadAsync(CancellationToken ct);

    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    /// <exception cref="TayOs.Services.ProviderDisabledException">The owner hasn't enabled the catalog's provider.</exception>
    Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct);

    Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(CancellationToken ct);
    Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(string groupId, CancellationToken ct);
    Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(CancellationToken ct);
    Task<IReadOnlyList<TrafficNearbyPlace>> ListNearbyAsync(CancellationToken ct);

    Task<AddTrafficCameraResult> AddAsync(TrafficCameraListing camera, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> ResumeAsync(long id, CancellationToken ct);

    /// <summary>Turns cameras near the owner's saved ski resorts on or off.</summary>
    Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct);
}

/// <summary>
/// <paramref name="ProviderName"/> names the catalog's provider, or is null when no catalog is registered.
/// <paramref name="Enabled"/> is whether the owner has enabled it.
/// </summary>
public sealed record TrafficSettingsData(string? ProviderName, bool Enabled, IReadOnlyList<TrafficCameraRow> Cameras)
{
    public bool SupportsBrowsing { get; init; }

    /// <summary>
    /// Whether the owner shows traffic cameras near their saved ski resorts, or null when ski resorts aren't available.
    /// </summary>
    public bool? NearbyResortCameras { get; init; }
}

public sealed record TrafficNearbyResortsControl(bool On, bool Busy, EventCallback<bool> Changed);

/// <summary>
/// A saved camera. <paramref name="CatalogId"/> is its ID in the registered catalog, or null when it came from another source.
/// <paramref name="NoLongerListed"/> is true only when the catalog was read and doesn't list it.
/// </summary>
public sealed record TrafficCameraRow(long Id, string? CatalogId, string Name, bool NoLongerListed)
{
    public bool ResumeRequired { get; init; }
}

public sealed record TrafficSearchControl(string Query, bool Busy, string ProviderName, EventCallback<string> QueryChanged,
    EventCallback Submit);

public sealed record TrafficBrowseControl(bool Browsing, bool Busy, IReadOnlyList<TrafficCameraGroup>? Groups,
    string? GroupId, EventCallback<bool> ModeChanged, EventCallback<string> GroupChanged)
{
    public bool SupportsBrowsing { get; init; } = true;
    public bool Mapping { get; init; }
    public EventCallback ShowMap { get; init; }
}

public sealed record TrafficGroupControl(TrafficCameraGroup Group, IReadOnlyList<TrafficCameraListing> Cameras,
    Func<TrafficCameraListing, PaneButton> AddAction);

public sealed record TrafficNearbyPlace(long Id, string Name, IReadOnlyList<TrafficNearbyCamera> Cameras)
{
    public const int RadiusKm = 25;
    public const int MaxCameras = 10;
}

public sealed record TrafficNearbyCamera(TrafficCameraListing Camera, double DistanceKm);

public sealed record TrafficMapControl(IReadOnlyList<TrafficMapMarker> Markers,
    IReadOnlyList<(double X, double Y, double Width)> Outlines, IReadOnlySet<string> Saved, string LevelLabel,
    string? SelectedId, PaneListControl? Selection, EventCallback<string> Select, EventCallback Back);

public sealed record TrafficMapMarker(double X, double Y, IReadOnlyList<TrafficCameraListing> Cameras, bool CanZoom)
{
    public string Id => Cameras[0].CameraId;
}

/// <summary>The owner's saved cameras with their current snapshots, for the Traffic pane.</summary>
public interface ITrafficPaneInputs
{
    /// <summary>
    /// The saved cameras in their saved order, each with its current snapshot. Snapshots are read only while the camera
    /// provider is enabled; otherwise <see cref="TrafficPaneData.Enabled"/> is false and no snapshot is read.
    /// </summary>
    Task<TrafficPaneData> ReadAsync(CancellationToken ct);
}

/// <summary>
/// <paramref name="ProviderName"/> names the camera provider, or is null when none is registered. <paramref name="Credit"/>
/// is the provider's attribution, set while <paramref name="Enabled"/>.
/// </summary>
public sealed record TrafficPaneData(string? ProviderName, bool Enabled, TrafficImageCredit? Credit,
    IReadOnlyList<TrafficCameraSnapshot> Cameras);

public sealed record TrafficCameraSnapshot(long Id, string Name, TrafficSnapshot Snapshot);

/// <summary>One camera's snapshot card, with the time it was read so the renderer can show the capture age.</summary>
public sealed record TrafficSnapshotControl(TrafficCameraSnapshot Camera, string ProviderName, TrafficImageCredit Credit,
    DateTimeOffset Now)
{
    public bool IsStale => Camera.Snapshot.CapturedAt is not { } captured || Now - captured > TrafficSnapshot.StaleAfter;
}
