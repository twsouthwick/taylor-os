using Microsoft.AspNetCore.Http.Features;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Weather;

/// <summary>
/// One of the owner's saved weather places, built by the <see cref="IWeatherPlaceFeatureContext"/> chain. Forecast, radar and
/// alert providers add <see cref="IForecastFeature"/>, <see cref="IRadarFeature"/> and <see cref="IAlertFeature"/> only where
/// they can serve the place. <see cref="Name"/> is the owner's label, or the city when the place has none.
/// </summary>
public interface IWeatherPlace : IFeatureHost
{
    long Id { get; }
    string Name { get; }
    double Latitude { get; }
    double Longitude { get; }
}

/// <summary>
/// The setup a saved weather place is built with. Links registered with
/// <c>AddFeatureProvider&lt;IWeatherPlaceFeatureContext, T&gt;</c> change <c>Host.Features</c>.
/// </summary>
public interface IWeatherPlaceFeatureContext : IFeatureContext<IWeatherPlace>
{
    ITayOsUser User { get; }

    /// <summary>The owner who saved the place.</summary>
    Guid OwnerId => User.Id;
}

/// <summary>The place's current conditions and forecast, from a forecast provider such as <c>TayOs.Provider.OpenMeteo</c>.</summary>
public interface IForecastFeature
{
    /// <summary>The attribution the provider's terms require, shown in the Weather pane.</summary>
    WeatherCredit Credit { get; }

    /// <exception cref="WeatherUnavailableException">The provider is unavailable.</exception>
    Task<WeatherReport> ReadWeatherAsync(CancellationToken ct);
}

/// <summary>Recent precipitation radar centered on the place, from a radar provider such as <c>TayOs.Provider.Noaa</c>.</summary>
public interface IRadarFeature
{
    /// <exception cref="RadarUnavailableException">The provider is unavailable.</exception>
    Task<RadarReport> ReadRadarAsync(CancellationToken ct);
}

/// <summary>Active official alerts for the place, from an alert provider such as <c>TayOs.Provider.Noaa</c>.</summary>
public interface IAlertFeature
{
    /// <exception cref="AlertsUnavailableException">The provider is unavailable.</exception>
    Task<AlertReport> ReadAlertsAsync(CancellationToken ct);
}

/// <summary>Place search, which isn't tied to a saved place. Implemented by a forecast provider such as <c>TayOs.Provider.OpenMeteo</c>.</summary>
public interface IWeatherPlaceSearch
{
    /// <exception cref="WeatherUnavailableException">The provider is unavailable.</exception>
    Task<IReadOnlyList<WeatherLocation>> SearchAsync(ITayOsUser user, string query, CancellationToken ct);
}

/// <summary>
/// The current user's saved places as <see cref="IWeatherPlace"/> hosts, added by the Weather module. The first read loads
/// them and adds each to the user's features with <c>AddKeyed(id, place)</c>; a read after they change rebuilds them.
/// </summary>
public interface IUserWeatherPlaces
{
    /// <summary>Published after an owner changes their saved places.</summary>
    static ChangeTopic Changed { get; } = new("weather.places");

    /// <summary>The saved places, the default first, then by label or city.</summary>
    Task<IReadOnlyList<IWeatherPlace>> ListAsync(CancellationToken ct);

    /// <summary>The saved place with <paramref name="id"/>, or null when the owner hasn't saved it.</summary>
    Task<IWeatherPlace?> GetAsync(long id, CancellationToken ct);
}

public static class WeatherPlaceUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's saved weather places. Requires the Weather module.</summary>
        public IUserWeatherPlaces WeatherPlaces => user.Features.GetRequiredFeature<IUserWeatherPlaces>();

        /// <summary>The user's stored places and weather preferences, which change them. Requires the Weather module.</summary>
        public IWeatherPlaces SavedWeatherPlaces => user.Features.GetRequiredFeature<IWeatherPlaces>();

        /// <summary>The user's daily forecast at their default place, or null when the Weather module isn't added.</summary>
        public IDailyWeather? DailyWeather => user.Features.Get<IDailyWeather>();
    }
}

/// <summary>Reads provider-validated PNGs from the radar cache without fetching on a miss.</summary>
public interface IRadarImageReader
{
    const string RoutePrefix = "/weather/radar/images";

    ReadOnlyMemory<byte>? ReadCachedPng(Guid key);
}

/// <summary>Current conditions and the forecast from one provider response, retrieved at <paramref name="RetrievedAt"/>.</summary>
public sealed record WeatherReport(DateTimeOffset RetrievedAt, CurrentWeather? Current, WeatherForecast? Forecast);

/// <summary>Provider-neutral sky conditions. Unknown means a provider reported a condition that it could not map.</summary>
public enum WeatherCondition
{
    Unknown,
    Clear,
    MostlyClear,
    PartlyCloudy,
    Cloudy,
    Fog,
    Drizzle,
    FreezingDrizzle,
    Rain,
    FreezingRain,
    Snow,
    Showers,
    Thunderstorm,
}

public sealed record CurrentWeather(DateTimeOffset ModelTime, double? Temperature, double? FeelsLike,
    double? WindSpeed, double? Humidity, double? Precipitation)
{
    /// <summary>Null when the provider did not report a condition.</summary>
    public WeatherCondition? Condition { get; init; }

    /// <summary>Whether the model time is in daylight, or null when the provider did not say.</summary>
    public bool? IsDay { get; init; }
}

/// <summary>Hourly and daily forecasts in metric units. Times are instants; show them in <paramref name="TimeZone"/>.</summary>
public sealed record WeatherForecast(TimeZoneInfo TimeZone, IReadOnlyList<HourlyForecast> Hours, IReadOnlyList<DailyForecast> Days);

public sealed record HourlyForecast(DateTimeOffset Time, double? Temperature, double? PrecipitationChance,
    double? WindSpeed, double? WindGusts)
{
    /// <inheritdoc cref="CurrentWeather.Condition"/>
    public WeatherCondition? Condition { get; init; }

    /// <summary>Whether the forecast time is in daylight, or null when the provider did not say.</summary>
    public bool? IsDay { get; init; }
}

public sealed record DailyForecast(DateOnly Date, double? High, double? Low, double? PrecipitationChance,
    double? WindSpeed, double? WindGusts, DateTimeOffset? Sunrise, DateTimeOffset? Sunset)
{
    /// <inheritdoc cref="CurrentWeather.Condition"/>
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
