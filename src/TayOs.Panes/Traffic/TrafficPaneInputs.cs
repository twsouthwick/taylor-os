using Microsoft.AspNetCore.Components;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

/// <summary>The owner's saved cameras and the camera catalog, for the Traffic cameras Settings tab.</summary>
public interface ITrafficSettingsInputs
{
    /// <summary>
    /// The saved cameras and whether the catalog can be searched. Saved cameras are checked against the catalog only while
    /// its provider is enabled.
    /// </summary>
    Task<TrafficSettingsData> ReadAsync(CancellationToken ct);

    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    /// <exception cref="TayOs.Services.ProviderDisabledException">The owner hasn't enabled the catalog's provider.</exception>
    Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct);

    Task<AddTrafficCameraResult> AddAsync(TrafficCameraListing camera, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
}

/// <summary>
/// <paramref name="ProviderName"/> names the catalog's provider, or is null when no catalog is registered.
/// <paramref name="Enabled"/> is whether the owner has enabled it.
/// </summary>
public sealed record TrafficSettingsData(string? ProviderName, bool Enabled, IReadOnlyList<TrafficCameraRow> Cameras);

/// <summary>
/// A saved camera. <paramref name="CatalogId"/> is its ID in the registered catalog, or null when it came from another source.
/// <paramref name="NoLongerListed"/> is true only when the catalog was read and doesn't list it.
/// </summary>
public sealed record TrafficCameraRow(long Id, string? CatalogId, string Name, bool NoLongerListed);

public sealed record TrafficSearchControl(string Query, bool Busy, string ProviderName, EventCallback<string> QueryChanged,
    EventCallback Submit);
