using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

internal sealed class WeatherTodaySetup(IWeatherPaneInputs inputs, PaneRoutes routes) : ITodaySetupSource
{
    public TodaySetupChoice? Choice => routes.Href(WeatherPaneView.Setup) is { } href ? new(WeatherPaneView.SetupTitle, href) : null;

    public IReadOnlyList<ChangeTopic> Topics { get; } = [WeatherPaneView.SavedPlacesChanged];

    public async Task<bool> HasSourcesAsync(CancellationToken ct) => (await inputs.ListAsync(ct)).Count > 0;
}
