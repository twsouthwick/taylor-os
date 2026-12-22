using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

public interface IWeatherPaneInputs
{
    Task<List<SavedWeatherPlace>> ListAsync(CancellationToken ct);
    Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct);
    Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct);
    Task<bool> RenameAsync(long id, string label, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> SetDefaultAsync(long id, CancellationToken ct);
    Task<WeatherReport> ReadWeatherAsync(WeatherLocation location, CancellationToken ct);
    Task<TemperatureUnit> ReadUnitAsync(CancellationToken ct);
    Task SetUnitAsync(TemperatureUnit unit, CancellationToken ct);
    Task<RadarReport> ReadRadarAsync(WeatherLocation location, CancellationToken ct);
}

/// <summary>Current conditions and the forecast from one provider response, retrieved at <paramref name="RetrievedAt"/>.</summary>
public sealed record WeatherReport(DateTimeOffset RetrievedAt, CurrentWeather? Current, WeatherForecast? Forecast);

public sealed record CurrentWeather(DateTimeOffset ModelTime, double? Temperature, double? FeelsLike,
    double? WindSpeed, double? Humidity, double? Precipitation);

/// <summary>Hourly and daily forecasts in metric units. Times are instants; show them in <paramref name="TimeZone"/>.</summary>
public sealed record WeatherForecast(TimeZoneInfo TimeZone, IReadOnlyList<HourlyForecast> Hours, IReadOnlyList<DailyForecast> Days);

public sealed record HourlyForecast(DateTimeOffset Time, double? Temperature, double? PrecipitationChance,
    double? WindSpeed, double? WindGusts);

public sealed record DailyForecast(DateOnly Date, double? High, double? Low, double? PrecipitationChance,
    double? WindSpeed, double? WindGusts, DateTimeOffset? Sunrise, DateTimeOffset? Sunset);

public sealed class WeatherUnavailableException() : Exception("Open-Meteo is temporarily unavailable.");

public enum RadarCoverage
{
    Covered,
    NotCovered,
}

public enum RadarFrameState
{
    Precipitation,
    NoPrecipitation,
    Unavailable,
}

/// <summary>One radar frame captured at <paramref name="CapturedAt"/>. <paramref name="Image"/> is set unless the frame is unavailable.</summary>
public sealed record RadarFrame(DateTimeOffset CapturedAt, RadarFrameState State, string? Image);

/// <summary>
/// Recent precipitation radar centered on a place, oldest frame first. Images are
/// <see cref="Width"/> × <see cref="Height"/> pixels and share the optional <paramref name="BaseMap"/>.
/// </summary>
public sealed record RadarReport(DateTimeOffset RetrievedAt, RadarCoverage Coverage, IReadOnlyList<RadarFrame> Frames, string? BaseMap)
{
    public const int Width = 600;
    public const int Height = 400;

    public static RadarReport NotCovered(DateTimeOffset retrievedAt) => new(retrievedAt, RadarCoverage.NotCovered, [], null);
}

public sealed class RadarUnavailableException() : Exception("NOAA/NWS radar is temporarily unavailable.");
