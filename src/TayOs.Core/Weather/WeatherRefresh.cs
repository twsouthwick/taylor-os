using TayOs.Models;

namespace TayOs.Weather;

/// <summary>The well-known Weather job kinds. Their names are stored, so they never change.</summary>
public static class WeatherJobKinds
{
    /// <summary>Refreshes the forecast, alerts and radar for every one of the owner's saved places.</summary>
    public static JobKind RefreshWeather { get; } = new("RefreshWeather");
}

/// <summary>The labels shown with a <see cref="WeatherJobKinds.RefreshWeather"/> job.</summary>
public static class WeatherRefreshRequest
{
    public static string Source { get; } = "weather";
    public static string Title { get; } = "Refresh weather for saved places";
}

public static class WeatherChangeTopics
{
    /// <summary>Published after a saved place's latest readings change, such as when a refresh finishes a place.</summary>
    public static ChangeTopic Readings { get; } = new("weather.readings");
}

/// <summary>
/// A saved place's most recent forecast, alert and radar reads, whether from a refresh or an earlier direct read. A failed
/// read keeps the last report and sets its failed flag; a later successful read clears it. Null reports haven't been read.
/// A read whose provider the owner turned off drops that report and names the provider instead, until a read succeeds.
/// </summary>
public sealed record LatestWeather
{
    public static LatestWeather None { get; } = new();

    public WeatherReport? Weather { get; init; }
    public bool WeatherFailed { get; init; }
    public AlertReport? Alerts { get; init; }
    public bool AlertsFailed { get; init; }
    public string? AlertsDisabled { get; init; }
    public RadarReport? Radar { get; init; }
    public bool RadarFailed { get; init; }
    public string? RadarDisabled { get; init; }
}

/// <summary>
/// The place's latest readings in this app instance, added by the Weather module over the place's forecast, alert and radar
/// features, so readers can show them without calling the provider again.
/// </summary>
public interface ILatestWeatherFeature
{
    LatestWeather Read();
}
