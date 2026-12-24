using Microsoft.AspNetCore.Components;
using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

public sealed record WeatherSearchControl(string Query, bool Busy, EventCallback<string> QueryChanged, EventCallback Submit);

public sealed record WeatherEditorControl(long PlaceId, string PlaceName, string Label, bool Busy, bool IsDefault, EventCallback<string> LabelChanged,
    EventCallback Rename, EventCallback SetDefault, EventCallback Remove);

public sealed record WeatherConditionsControl(string Place, CurrentWeather? Current, bool IsStale, bool Loading, EventCallback Refresh)
{
    public TemperatureUnit Unit { get; init; }
    public TimeZoneInfo? TimeZone { get; init; }
    public WeatherCredit? Credit { get; init; }
}

public sealed record WeatherForecastControl(WeatherForecast Forecast, DateTimeOffset RetrievedAt, bool IsStale, TemperatureUnit Unit)
{
    public WeatherCredit? Credit { get; init; }
}

/// <summary>The alerts still active at render time; <paramref name="Alerts"/> excludes any that have expired.</summary>
public sealed record WeatherAlertsControl(string Place, IReadOnlyList<WeatherAlert> Alerts, DateTimeOffset RetrievedAt,
    bool Loading, EventCallback Refresh)
{
    public TimeZoneInfo? TimeZone { get; init; }
}

/// <summary>A radar report with the controller-owned frame selection and playback state.</summary>
public sealed record WeatherRadarControl(string Place, RadarReport Report, int Frame, bool Playing, bool Loading,
    EventCallback TogglePlayback, EventCallback<int> SelectFrame, EventCallback Refresh)
{
    public TimeZoneInfo? TimeZone { get; init; }
    public bool IsStale { get; init; }
}

public sealed record WeatherUnitControl(TemperatureUnit Unit, bool Busy, EventCallback<TemperatureUnit> Changed);
