using Microsoft.AspNetCore.Components;
using TayOs.Models;
using TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

public sealed record WeatherSearchControl(string Query, bool Busy, int FocusVersion, EventCallback<string> QueryChanged, EventCallback Submit);

public sealed record WeatherSearchSetupControl(string ProviderName, PaneButton Enable, PaneButton Providers);

public sealed record WeatherSearchResult(long Id, string City, string Detail, bool Saved);

public sealed record WeatherSearchResultsControl(IReadOnlyList<WeatherSearchResult> Results, long? SelectedId,
    bool Busy, EventCallback<long> Select, PaneButton? Save);

public sealed record WeatherEditorControl(long PlaceId, string PlaceName, string Label, bool Busy, EventCallback<string> LabelChanged,
    EventCallback Rename, EventCallback Remove);

/// <summary>One saved place's tab. <paramref name="Name"/> is shown and may be truncated; <paramref name="FullName"/> is always available.</summary>
public sealed record WeatherPlaceTab(long Id, string Name, string FullName, bool IsDefault, int ActiveAlerts, AlertSeverity? AlertSeverity);

/// <summary>
/// The saved places, the default first, and the one whose weather is shown. A null <paramref name="Selected"/> shows the
/// Overview unless <see cref="NoneSelected"/>, such as for a link to an unavailable place.
/// </summary>
public sealed record WeatherTabsControl(IReadOnlyList<WeatherPlaceTab> Places, long? Selected, EventCallback<long> Select,
    EventCallback ShowOverview)
{
    public bool NoneSelected { get; init; }
}

public sealed record WeatherOverviewControl(IReadOnlyList<WeatherOverviewPlace> Places, EventCallback<long> Select);

public sealed record WeatherOverviewPlace(WeatherLocation Location, string Name, string FullName, string Temperature,
    bool IsStale, AlertSeverity? AlertSeverity)
{
    public WeatherCondition? Condition { get; init; }
    public bool? IsDay { get; init; }
}

public sealed record WeatherConditionsControl(string Place, CurrentWeather? Current, bool IsStale)
{
    public TemperatureUnit Unit { get; init; }
    public TimeZoneInfo? TimeZone { get; init; }

    /// <summary>The forecast for the place's current day, or null when the forecast doesn't include it.</summary>
    public DailyForecast? Today { get; init; }
}

public sealed record WeatherForecastControl(WeatherForecast Forecast, DateTimeOffset RetrievedAt, bool IsStale, TemperatureUnit Unit)
{
    /// <summary>
    /// The current instant, whose hour the hourly strip highlights and whose day the 7-day outlook labels "Today". Null marks
    /// neither.
    /// </summary>
    public DateTimeOffset? Now { get; init; }

    /// <summary>The place's name, used for the zone label when its zone has no readable name.</summary>
    public string Place { get; init; } = "";

    /// <summary>The browser's time zone. The zone label is hidden while it has the place's offset; null always shows it.</summary>
    public TimeZoneInfo? DeviceZone { get; init; }
}

public sealed record WeatherCreditsControl(IReadOnlyList<WeatherCredit> Forecasts, bool Alerts, bool Radar, bool PlaceSearch);

/// <summary>
/// The alerts still active at <paramref name="Now"/>, most severe first; <paramref name="Alerts"/> excludes any that have
/// expired.
/// </summary>
public sealed record WeatherAlertsControl(string Place, IReadOnlyList<WeatherAlert> Alerts, DateTimeOffset RetrievedAt, DateTimeOffset Now)
{
    public TimeZoneInfo? TimeZone { get; init; }
}

/// <summary>
/// A radar report for the saved place <paramref name="PlaceId"/>, shown as <paramref name="Place"/>. The view owns frame
/// selection and its looping playback, which reset only when the place changes.
/// </summary>
public sealed record WeatherRadarControl(long PlaceId, string Place, RadarReport Report)
{
    public TimeZoneInfo? TimeZone { get; init; }
    public bool IsStale { get; init; }
}

/// <summary>
/// The units shown. <see cref="IsDefault"/> marks the browser locale's default, shown until the owner picks units.
/// </summary>
public sealed record WeatherUnitControl(TemperatureUnit Unit, bool Busy, EventCallback<TemperatureUnit> Changed)
{
    public bool IsDefault { get; init; }
}
