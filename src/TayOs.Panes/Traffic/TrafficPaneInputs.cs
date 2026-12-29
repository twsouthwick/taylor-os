using Microsoft.AspNetCore.Components;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

/// <summary>
/// The owner's saved cameras and every registered camera catalog, for the Traffic cameras Settings tab. Reads combine the
/// catalogs the owner can use, each checked on its own. They throw <see cref="TayOs.Services.ProviderDisabledException"/>
/// when no catalog is enabled and <see cref="TrafficCatalogUnavailableException"/> when no enabled catalog can be read;
/// otherwise a catalog that can't be read is named in <see cref="TrafficResults{T}.Unavailable"/>.
/// </summary>
public interface ITrafficSettingsInputs
{
    /// <summary>The saved cameras and the registered sources, without reading any provider.</summary>
    Task<TrafficSettingsData> ReadAsync(CancellationToken ct);

    Task<TrafficResults<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct);

    /// <summary>Every enabled catalog's groups, with IDs scoped to their source.</summary>
    Task<TrafficResults<TrafficCameraGroup>> ListGroupsAsync(CancellationToken ct);

    /// <summary>The cameras in a group from <see cref="ListGroupsAsync"/>, read from that group's source only.</summary>
    Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(string groupId, CancellationToken ct);

    Task<TrafficResults<TrafficCameraListing>> ListLocatedAsync(CancellationToken ct);
    Task<TrafficResults<TrafficNearbyPlace>> ListNearbyAsync(CancellationToken ct);

    /// <summary>Saves <paramref name="camera"/> from the catalog its <see cref="TrafficCameraListing.Source"/> names.</summary>
    Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(TrafficCameraListing camera, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> ResumeAsync(long id, CancellationToken ct);

    /// <summary>Turns cameras near the owner's saved ski resorts on or off.</summary>
    Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct);
}

/// <summary>A registered camera source. <paramref name="Enabled"/> is whether the owner can use it.</summary>
public sealed record TrafficSource(string Id, string Name, bool Enabled)
{
    public bool SupportsBrowsing { get; init; }
}

public sealed record TrafficNearbyResortsControl(bool On, bool Busy, EventCallback<bool> Changed);

/// <summary>
/// <paramref name="Items"/> combined from every enabled source that could be read, in source order.
/// <paramref name="Unavailable"/> names the enabled sources that couldn't be.
/// </summary>
public sealed record TrafficResults<T>(IReadOnlyList<T> Items, IReadOnlyList<string> Unavailable)
{
    public static TrafficResults<T> Empty { get; } = new([], []);
}

/// <summary><paramref name="Sources"/> lists every registered camera source in registration order.</summary>
public sealed record TrafficSettingsData(IReadOnlyList<TrafficSource> Sources, IReadOnlyList<TrafficCameraRow> Cameras)
{
    public bool Enabled => Sources.Any(source => source.Enabled);
    public bool SupportsBrowsing => Sources.Any(source => source.Enabled && source.SupportsBrowsing);

    public TrafficSource? Source(string id) => Sources.FirstOrDefault(source => source.Id == id);

    /// <summary>
    /// Whether the owner shows traffic cameras near their saved ski resorts, or null when ski resorts aren't available.
    /// </summary>
    public bool? NearbyResortCameras { get; init; }
}

/// <summary>
/// A saved camera from the source with provider ID <paramref name="Source"/>. <paramref name="NoLongerListed"/> is true only
/// when that source's catalog was read and doesn't list it. <see cref="SourceName"/> is null when no registered provider
/// serves the source, so the camera is unavailable.
/// </summary>
public sealed record TrafficCameraRow(long Id, string Source, string CameraId, string Name, bool NoLongerListed)
{
    public bool ResumeRequired { get; init; }
    public string? SourceName { get; init; }
}

/// <summary>Keys that identify a camera across sources.</summary>
public static class TrafficCameraKeys
{
    private const char Separator = ':';

    public static string Of(string source, string cameraId) => $"{source}{Separator}{cameraId}";
    public static string Of(TrafficCameraListing camera) => Of(camera.Source, camera.CameraId);

    /// <summary>
    /// Splits a source-scoped key, such as a combined group ID. Provider IDs never contain the separator, so the first one
    /// ends the source.
    /// </summary>
    public static bool TrySplit(string key, out string source, out string id)
    {
        var separator = key.IndexOf(Separator);
        source = separator > 0 ? key[..separator] : "";
        id = separator > 0 ? key[(separator + 1)..] : "";
        return separator > 0;
    }
}

/// <summary><paramref name="Sources"/> names the enabled sources the search reads.</summary>
public sealed record TrafficSearchControl(string Query, bool Busy, IReadOnlyList<string> Sources, EventCallback<string> QueryChanged,
    EventCallback Submit);

public sealed record TrafficBrowseControl(bool Browsing, bool Busy, IReadOnlyList<TrafficCameraGroup>? Groups,
    string? GroupId, EventCallback<bool> ModeChanged, EventCallback<string> GroupChanged)
{
    public bool SupportsBrowsing { get; init; } = true;
    public bool Mapping { get; init; }
    public EventCallback ShowMap { get; init; }
}

public sealed record TrafficGroupControl(TrafficCameraGroup Group, IReadOnlyList<TrafficCameraListing> Cameras,
    Func<TrafficCameraListing, PaneButton> AddAction)
{
    /// <summary>The name shown with each camera, for its source.</summary>
    public Func<TrafficCameraListing, string?> SourceName { get; init; } = _ => null;
}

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
    public string Id => TrafficCameraKeys.Of(Cameras[0]);
}

/// <summary>The owner's saved cameras with their current snapshots, for the Traffic pane.</summary>
public interface ITrafficPaneInputs
{
    /// <summary>
    /// The saved cameras in their saved order, each with its current snapshot. Snapshots are read only from enabled sources;
    /// cameras from a registered source that isn't enabled are left out and the source is listed as not enabled.
    /// </summary>
    Task<TrafficPaneData> ReadAsync(CancellationToken ct);
}

/// <summary><paramref name="Sources"/> lists every registered camera source in registration order.</summary>
public sealed record TrafficPaneData(IReadOnlyList<TrafficSource> Sources, IReadOnlyList<TrafficCameraSnapshot> Cameras)
{
    public bool Enabled => Sources.Any(source => source.Enabled);
}

/// <summary>
/// A saved camera's snapshot. <see cref="SourceName"/> and <see cref="Credit"/> come from the source's snapshot reader, and
/// are null when no registered provider serves the source.
/// </summary>
public sealed record TrafficCameraSnapshot(long Id, string Name, TrafficSnapshot Snapshot)
{
    public string? SourceName { get; init; }
    public TrafficImageCredit? Credit { get; init; }
}

/// <summary>One camera's snapshot card, with the time it was read so the renderer can show the capture age.</summary>
public sealed record TrafficSnapshotControl(TrafficCameraSnapshot Camera, DateTimeOffset Now)
{
    public bool IsStale => Camera.Snapshot.CapturedAt is not { } captured || Now - captured > TrafficSnapshot.StaleAfter;
}

/// <summary>Formats lists of source names for messages.</summary>
public static class TrafficSourceNames
{
    /// <summary>"A", "A and B" or "A, B and C".</summary>
    public static string Join(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}",
    };
}
