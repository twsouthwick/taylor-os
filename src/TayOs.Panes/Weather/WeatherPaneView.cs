using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPaneView : ControlPaneView<WeatherTab>, IPaneView
{
    public static ChangeTopic SavedPlacesChanged { get; } = new("weather.saved-places");

    public override string Id => "weather";
    public override string Title => "Weather";
    public override string Icon => "☀";
}
