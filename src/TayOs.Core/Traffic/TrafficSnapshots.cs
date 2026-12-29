using TayOs.Services;

namespace TayOs.Traffic;

public enum TrafficSnapshotState
{
    /// <summary>A validated snapshot is cached and served from <see cref="TrafficSnapshot.ImageUrl"/>.</summary>
    Available,

    /// <summary>The snapshot can't be shown: the fetch was blocked, failed or returned something that isn't a valid image.</summary>
    Unavailable,

    /// <summary>The catalog no longer lists the camera, so nothing was fetched.</summary>
    NotListed,
}

/// <summary>
/// A camera's current snapshot. <paramref name="ImageUrl"/> is a same-origin path to the cached bytes and is set only when
/// <paramref name="State"/> is <see cref="TrafficSnapshotState.Available"/>. <paramref name="CapturedAt"/> is the image's
/// own capture time, or null when the source didn't say.
/// </summary>
public sealed record TrafficSnapshot(TrafficSnapshotState State, string? ImageUrl = null, DateTimeOffset? CapturedAt = null)
{
    public string? Caption { get; init; }
    public string? AdditionalCredit { get; init; }

    /// <summary>How often a pane re-reads the snapshots it shows while it's open.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(2);

    /// <summary>A snapshot captured longer ago than this, or at an unknown time, is shown as stale.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    public static TrafficSnapshot Unavailable { get; } = new(TrafficSnapshotState.Unavailable);
    public static TrafficSnapshot NotListed { get; } = new(TrafficSnapshotState.NotListed);
}

/// <summary>The attribution shown with every snapshot from a provider, linking to <paramref name="Link"/>.</summary>
public sealed record TrafficImageCredit(string Text, Uri Link)
{
    public Uri? LicenseLink { get; init; }
}

/// <summary>
/// Reads current snapshots for the owner's cameras, implemented by each camera provider and registered with
/// <c>TryAddEnumerable</c>. Its <see cref="Provider"/> ID matches the <see cref="SavedTrafficCamera.Source"/> of the cameras
/// it serves. The provider resolves the image from its own catalog, so only cameras it lists are fetched.
/// <see cref="ReadAsync"/> never fetches a camera the owner hasn't saved; <see cref="ReadListedAsync"/> serves the Traffic
/// module's nearby cameras.
/// </summary>
public interface ITrafficSnapshotReader
{
    /// <summary>The provider the owner opts in to. Its ID is the <see cref="SavedTrafficCamera.Source"/> of its cameras.</summary>
    IntegrationProvider Provider { get; }

    TrafficImageCredit Credit { get; }

    /// <summary>
    /// The current snapshot for the saved camera with catalog ID <paramref name="cameraId"/>. A camera the catalog no longer
    /// lists reads as <see cref="TrafficSnapshotState.NotListed"/>; failures read as
    /// <see cref="TrafficSnapshotState.Unavailable"/>.
    /// </summary>
    /// <exception cref="ProviderDisabledException">The owner hasn't enabled <see cref="Provider"/>.</exception>
    Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct);

    /// <summary>
    /// The current snapshot for a camera the catalog lists that the owner hasn't necessarily saved. Only the Traffic module
    /// calls it, for the few cameras it chose near one of the owner's saved places while they're on screen. A camera the
    /// catalog doesn't list reads as <see cref="TrafficSnapshotState.NotListed"/> and isn't fetched. Readers that don't serve
    /// nearby cameras read every camera as <see cref="TrafficSnapshotState.Unavailable"/>.
    /// </summary>
    /// <exception cref="ProviderDisabledException">The owner hasn't enabled <see cref="Provider"/>.</exception>
    Task<TrafficSnapshot> ReadListedAsync(ITayOsUser user, string cameraId, CancellationToken ct) =>
        Task.FromResult(TrafficSnapshot.Unavailable);
}
