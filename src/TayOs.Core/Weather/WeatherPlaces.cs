namespace TayOs.Weather;

public sealed record WeatherLocation(long Id, string City, string? Region, string? Country, double Latitude, double Longitude)
{
    public const int MaxNameLength = 200;

    /// <summary>The place's elevation in metres, when the search provider reports it.</summary>
    public double? Elevation { get; init; }

    public bool IsValid => Id > 0 && !string.IsNullOrWhiteSpace(City) && City.Length <= MaxNameLength
        && Region?.Length is not > MaxNameLength && Country?.Length is not > MaxNameLength
        && Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;
}

public sealed record SavedWeatherPlace(WeatherLocation Location, string? Label, bool IsDefault)
{
    public const int MaxLabelLength = 80;
    public bool ResumeRequired { get; init; }

    /// <summary>
    /// Changes whenever the place is saved again or resumed, so approvals captured for an earlier save don't carry over.
    /// </summary>
    public Guid Revision { get; init; }
}

public enum SaveWeatherPlaceResult
{
    Saved,
    AlreadySaved,
    LimitReached,
    SavedAsDefault,
}

/// <summary>The owner's weather units. Fahrenheit also shows wind in mph and precipitation in inches.</summary>
public enum TemperatureUnit
{
    Celsius,
    Fahrenheit,
}

/// <summary>
/// A user's saved places and weather preferences, read with <c>user.SavedWeatherPlaces</c>. The default place feeds the
/// Today weather summary.
/// </summary>
public interface IWeatherPlaces
{
    const int MaxPlaces = 50;

    /// <summary>Saved places, the default first, then by label or city.</summary>
    Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct);

    /// <summary>Checks the saved configuration before reading a forecast or companion capability.</summary>
    async Task<bool> CanReadAsync(long id, bool requireForecast, CancellationToken ct) =>
        (await ListAsync(ct)).Any(place => place.Location.Id == id && (!requireForecast || !place.ResumeRequired));

    Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct);
    Task<bool> RenameAsync(long id, string label, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> SetDefaultAsync(long id, CancellationToken ct);
    Task<bool> ResumeAsync(long id, CancellationToken ct);
    /// <summary>The owner's chosen units, or null when they haven't chosen.</summary>
    Task<TemperatureUnit?> ReadUnitAsync(CancellationToken ct);

    /// <summary>Saves <paramref name="unit"/>, returning whether it changed.</summary>
    Task<bool> SetUnitAsync(TemperatureUnit unit, CancellationToken ct);
}
