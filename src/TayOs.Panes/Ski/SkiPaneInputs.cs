using TayOs.Models;
using TayOs.Mountains;

namespace TayOs.Components.Panes.Ski;

/// <summary>The owner's saved resorts and place search, for the Ski resorts Settings tab.</summary>
public interface ISkiSettingsInputs
{
    /// <summary>Saved resorts in the order they were added.</summary>
    Task<IReadOnlyList<SavedSkiResort>> ListAsync(CancellationToken ct);

    /// <summary>Whether place search is registered and turned on, without searching.</summary>
    Task<SkiPlaceSearchStatus> ReadSearchAsync(CancellationToken ct);

    /// <exception cref="SkiPlaceSearchUnavailableException">Place search isn't registered or can't be read.</exception>
    /// <exception cref="TayOs.Services.ProviderDisabledException">The owner has turned off the place search provider.</exception>
    Task<IReadOnlyList<SkiPlaceResult>> SearchAsync(string query, CancellationToken ct);

    Task<(AddSkiResortResult Outcome, long? Id)> AddAsync(NewSkiResort resort, CancellationToken ct);
    Task<bool> RenameAsync(long id, string name, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
}

/// <summary>
/// <paramref name="ProviderName"/> names the place search provider, or is null when none is registered.
/// <paramref name="Enabled"/> is whether the owner can search with it.
/// </summary>
public sealed record SkiPlaceSearchStatus(string? ProviderName, bool Enabled)
{
    public static SkiPlaceSearchStatus Unregistered { get; } = new(null, false);
}

/// <summary>A place search result. <paramref name="Elevation"/> is in metres when the provider reports it.</summary>
public sealed record SkiPlaceResult(long Id, string Name, string Detail, double Latitude, double Longitude, double? Elevation);

public sealed class SkiPlaceSearchUnavailableException() : Exception("Place search is temporarily unavailable.");

/// <summary>The owner's saved resorts as feature hosts, for the Ski pane.</summary>
public interface ISkiPaneInputs
{
    /// <summary>Topics, besides the saved resorts, whose changes should reload the pane, such as the owner's units.</summary>
    IReadOnlyList<ChangeTopic> ReloadTopics => [];

    /// <summary>The saved resorts in the order they were added, each with the features its providers bound.</summary>
    Task<IReadOnlyList<ISkiResort>> ListAsync(CancellationToken ct);

    /// <summary>The owner's chosen elevation unit, or null when they haven't chosen and the browser locale decides.</summary>
    Task<SkiElevationUnit?> ReadUnitAsync(CancellationToken ct);
}

public enum SkiElevationUnit
{
    Metres,
    Feet,
}
