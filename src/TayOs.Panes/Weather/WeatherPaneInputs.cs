using TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

public interface IWeatherPaneInputs
{
    Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct);
    Task<WeatherReport> ReadWeatherAsync(WeatherLocation location, CancellationToken ct);
    /// <summary>The owner's chosen units, or null when they haven't chosen and the pane shows the browser locale's default.</summary>
    Task<TemperatureUnit?> ReadUnitAsync(CancellationToken ct);
    /// <exception cref="TayOs.Services.ProviderDisabledException">The owner has turned off the radar provider.</exception>
    Task<RadarReport> ReadRadarAsync(WeatherLocation location, CancellationToken ct);

    /// <exception cref="TayOs.Services.ProviderDisabledException">The owner has turned off the alerts provider.</exception>
    Task<AlertReport> ReadAlertsAsync(WeatherLocation location, CancellationToken ct);

    /// <summary>
    /// The place's latest readings from a refresh or an earlier read, without calling a provider. A place outside radar or
    /// alert coverage reads as not covered.
    /// </summary>
    Task<PlaceReadings> ReadLatestAsync(WeatherLocation location, CancellationToken ct);
}

public interface IWeatherSettingsInputs
{
    Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct);
    Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct);
    Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct);
    Task<bool> RenameAsync(long id, string label, CancellationToken ct);
    Task<bool> RemoveAsync(long id, CancellationToken ct);
    Task<bool> SetDefaultAsync(long id, CancellationToken ct);
    Task<bool> ResumeAsync(long id, CancellationToken ct);
    /// <summary>The owner's chosen units, or null when they haven't chosen and the pane shows the browser locale's default.</summary>
    Task<TemperatureUnit?> ReadUnitAsync(CancellationToken ct);
    Task SetUnitAsync(TemperatureUnit unit, CancellationToken ct);
}

/// <summary>
/// A saved place's latest readings. A failed flag means the last read failed and the report, if any, is from before it.
/// Null reports haven't been read yet. A disabled provider name means the last read found that provider turned off.
/// </summary>
public sealed record PlaceReadings(WeatherReport? Weather, bool WeatherFailed, AlertReport? Alerts, bool AlertsFailed,
    RadarReport? Radar, bool RadarFailed)
{
    public string? AlertsDisabled { get; init; }
    public string? RadarDisabled { get; init; }

    public static PlaceReadings None { get; } = new(null, false, null, false, null, false);
}

public sealed record WeatherLocation(long Id, string City, string? Region, string? Country, double Latitude, double Longitude);

public sealed record SavedWeatherPlace(WeatherLocation Location, string? Label, bool IsDefault)
{
    public const int MaxLabelLength = 80;
    public bool ResumeRequired { get; init; }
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
/// Current conditions and the forecast from one provider response, retrieved at <paramref name="RetrievedAt"/>. Show
/// <see cref="Credit"/>, the attribution the provider's terms require, in the Weather pane.
/// </summary>
public sealed record WeatherReport(DateTimeOffset RetrievedAt, CurrentWeather? Current, WeatherForecast? Forecast)
{
    public WeatherCredit? Credit { get; init; }
}

/// <summary>"Weather data by <paramref name="Source"/>" linked to <paramref name="SourceUrl"/>, and its <paramref name="Licence"/>.</summary>
public sealed record WeatherCredit(string Source, string SourceUrl, string Licence, string LicenceUrl);

public sealed record CurrentWeather(DateTimeOffset ModelTime, double? Temperature, double? FeelsLike,
    double? WindSpeed, double? Humidity, double? Precipitation)
{
    public WeatherCondition? Condition { get; init; }
    public bool? IsDay { get; init; }
}

/// <summary>Hourly and daily forecasts in metric units. Times are instants; show them in <paramref name="TimeZone"/>.</summary>
public sealed record WeatherForecast(TimeZoneInfo TimeZone, IReadOnlyList<HourlyForecast> Hours, IReadOnlyList<DailyForecast> Days);

public sealed record HourlyForecast(DateTimeOffset Time, double? Temperature, double? PrecipitationChance,
    double? WindSpeed, double? WindGusts)
{
    public WeatherCondition? Condition { get; init; }
    public bool? IsDay { get; init; }
}

public sealed record DailyForecast(DateOnly Date, double? High, double? Low, double? PrecipitationChance,
    double? WindSpeed, double? WindGusts, DateTimeOffset? Sunrise, DateTimeOffset? Sunset)
{
    public WeatherCondition? Condition { get; init; }
}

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
