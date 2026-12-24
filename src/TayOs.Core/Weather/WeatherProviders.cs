using TayOs.Services.Weather;

namespace TayOs.Weather;

/// <summary>Place search and forecasts. Implemented by a forecast provider such as <c>TayOs.Weather.OpenMeteo</c>.</summary>
public interface IWeatherProvider
{
    /// <summary>The attribution the provider's terms require wherever its forecast is shown.</summary>
    WeatherCredit Credit { get; }

    Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct);
    Task<WeatherReport> ReadWeatherAsync(double latitude, double longitude, CancellationToken ct);
}

/// <summary>Recent precipitation radar. Implemented by a radar provider such as <c>TayOs.Weather.Noaa</c>.</summary>
public interface IRadarProvider
{
    Task<RadarReport> ReadRadarAsync(double latitude, double longitude, CancellationToken ct);
}

/// <summary>Reads provider-validated PNGs from the radar cache without fetching on a miss.</summary>
public interface IRadarImageReader
{
    const string RoutePrefix = "/weather/radar/images";

    ReadOnlyMemory<byte>? ReadCachedPng(Guid key);
}

/// <summary>Active official alerts. Implemented by an alert provider such as <c>TayOs.Weather.Noaa</c>.</summary>
public interface IAlertProvider
{
    Task<AlertReport> ReadAlertsAsync(double latitude, double longitude, CancellationToken ct);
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

/// <summary>One radar frame captured at <paramref name="CapturedAt"/>. <paramref name="Image"/> is the cached image URL, or null if unavailable.</summary>
public sealed record RadarFrame(DateTimeOffset CapturedAt, RadarFrameState State, string? Image);

/// <summary>
/// Recent precipitation radar centered on a place, oldest frame first. Images are
/// <see cref="Width"/> × <see cref="Height"/> pixels and share the optional <paramref name="BaseMap"/> image URL.
/// </summary>
public sealed record RadarReport(DateTimeOffset RetrievedAt, RadarCoverage Coverage, IReadOnlyList<RadarFrame> Frames, string? BaseMap)
{
    public const int Width = 600;
    public const int Height = 400;

    public static RadarReport NotCovered(DateTimeOffset retrievedAt) => new(retrievedAt, RadarCoverage.NotCovered, [], null);
}

public sealed class RadarUnavailableException() : Exception("NOAA/NWS radar is temporarily unavailable.");

public enum AlertCoverage
{
    Covered,
    NotCovered,
}

/// <summary>CAP severity, least to most severe.</summary>
public enum AlertSeverity
{
    Unknown,
    Minor,
    Moderate,
    Severe,
    Extreme,
}

/// <summary>
/// One official alert. <paramref name="Issuer"/> names the issuing office and <paramref name="IssuerLink"/> is the
/// agency's HTTPS page. Text fields are provider content and must be rendered as plain text.
/// </summary>
public sealed record WeatherAlert(string Id, string Event, AlertSeverity Severity, string? Headline, string? Area,
    DateTimeOffset? Effective, DateTimeOffset? Expires, DateTimeOffset? Ends, string Issuer, Uri IssuerLink,
    string? Description, string? Instruction)
{
    /// <summary>Whether the alert is still in force at <paramref name="now"/>.</summary>
    public bool IsActive(DateTimeOffset now) => (Expires is null || Expires > now) && (Ends is null || Ends > now);
}

/// <summary>Active alerts for a place, most severe first.</summary>
public sealed record AlertReport(DateTimeOffset RetrievedAt, AlertCoverage Coverage, IReadOnlyList<WeatherAlert> Alerts)
{
    public static AlertReport NotCovered(DateTimeOffset retrievedAt) => new(retrievedAt, AlertCoverage.NotCovered, []);
}

public sealed class AlertsUnavailableException() : Exception("NWS alerts are temporarily unavailable.");
