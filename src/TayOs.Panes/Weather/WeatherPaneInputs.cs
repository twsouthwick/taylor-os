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
    Task<CurrentWeather?> ReadCurrentAsync(WeatherLocation location, CancellationToken ct);
}

public sealed record CurrentWeather(DateTimeOffset ModelTime, double? Temperature, double? FeelsLike,
    double? WindSpeed, double? Humidity, double? Precipitation);

public sealed class WeatherUnavailableException() : Exception("Open-Meteo is temporarily unavailable.");
