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

    Task<AddTrafficCameraResult> AddAsync(TrafficCameraListing camera, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> ResumeAsync(long id, CancellationToken ct);
}

/// <summary>
/// <paramref name="ProviderName"/> names the catalog's provider, or is null when no catalog is registered.
/// <paramref name="Enabled"/> is whether the owner has enabled it.
/// </summary>
public sealed record TrafficSettingsData(string? ProviderName, bool Enabled, IReadOnlyList<TrafficCameraRow> Cameras)
{
    public bool SupportsBrowsing { get; init; }
}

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
    string? GroupId, EventCallback<bool> ModeChanged, EventCallback<string> GroupChanged);

public sealed record TrafficGroupControl(TrafficCameraGroup Group, IReadOnlyList<TrafficCameraListing> Cameras,
    Func<TrafficCameraListing, PaneButton> AddAction);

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
    /// <summary>A snapshot captured longer ago than this is marked stale.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    public bool IsStale => Camera.Snapshot.CapturedAt is not { } captured || Now - captured > StaleAfter;
}
