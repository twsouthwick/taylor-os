namespace TayOs.Services.Weather;

/// <summary>
/// The forecast for one date at the owner's default weather place. Temperatures are already in the owner's unit:
/// Fahrenheit when <paramref name="Fahrenheit"/> is set, otherwise Celsius. <paramref name="PrecipitationChance"/> is a
/// percentage.
/// </summary>
public sealed record DailyWeather(string Place, DateOnly Date, double? High, double? Low, double? PrecipitationChance,
    bool Fahrenheit, DateTimeOffset RetrievedAt);

/// <summary>The current user's daily forecast, registered by the Weather module.</summary>
public interface IDailyWeather
{
    /// <summary>Reads the forecast for <paramref name="date"/> at the owner's default place.</summary>
    /// <returns>Null when the owner hasn't chosen a default place.</returns>
    /// <exception cref="DailyWeatherUnavailableException">
    /// No forecast provider is added, it is unavailable, or its forecast doesn't cover <paramref name="date"/>.
    /// </exception>
    Task<DailyWeather?> ReadAsync(DateOnly date, CancellationToken ct);
}

public sealed class DailyWeatherUnavailableException(Exception? inner = null)
    : Exception("The weather forecast is unavailable.", inner);
