using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.Weather;

public sealed record WeatherSearchControl(string Query, bool Busy, EventCallback<string> QueryChanged, EventCallback Submit);

public sealed record WeatherEditorControl(string Label, bool Busy, bool IsDefault, EventCallback<string> LabelChanged,
    EventCallback Rename, EventCallback SetDefault, EventCallback Remove);

public sealed record WeatherConditionsControl(string Place, CurrentWeather? Current, bool IsStale, bool Loading, EventCallback Refresh);
