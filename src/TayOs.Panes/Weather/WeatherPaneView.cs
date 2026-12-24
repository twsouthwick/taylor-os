using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPaneView : ControlPaneView<WeatherTab>, IPaneView
{
    public static ChangeTopic SavedPlacesChanged { get; } = new("weather.saved-places");
    public static ChangeTopic PreferencesChanged { get; } = new("weather.preferences");

    /// <summary>Published after a saved place's latest forecast, alerts or radar change, such as during a refresh.</summary>
    public static ChangeTopic ReadingsChanged => TayOs.Weather.WeatherChangeTopics.Readings;

    /// <summary>The job that refreshes the forecast, alerts and radar for every saved place.</summary>
    public static JobKind RefreshKind => TayOs.Weather.WeatherJobKinds.RefreshWeather;

    public static string RefreshSource => TayOs.Weather.WeatherRefreshRequest.Source;
    public static string RefreshTitle => TayOs.Weather.WeatherRefreshRequest.Title;

    public const string PaneId = "weather";

    public override string Id => PaneId;
    public override string Title => "Weather";
    public override string Icon => "☀";

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<WeatherTodayCard>("weather-today", PaneRegion.Side)];
}
