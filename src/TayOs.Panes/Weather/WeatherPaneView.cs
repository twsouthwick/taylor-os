using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPaneView : ControlPaneView<WeatherTab>, IPaneView
{
    public static ChangeTopic SavedPlacesChanged { get; } = new("weather.saved-places");
    public static ChangeTopic PreferencesChanged { get; } = new("weather.preferences");

    public const string PaneId = "weather";

    public override string Id => PaneId;
    public override string Title => "Weather";
    public override string Icon => "☀";

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<WeatherTodayCard>("weather-today", PaneRegion.Side)];
}
