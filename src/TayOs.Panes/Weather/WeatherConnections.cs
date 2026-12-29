using TayOs.Models;
using TayOs.Services;
using TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherConnections : IConnectionGroup
{
    public string Id => WeatherPlacesSection.SectionId;
    public string Title => "Weather places";
    public string Icon => "☀";
    public IReadOnlyList<ChangeTopic> ChangeTopics => [WeatherPaneView.SavedPlacesChanged, WeatherPaneView.PreferencesChanged];
    public bool ClaimsService(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
        capability == typeof(IForecastFeature) || capability == typeof(IWeatherPlaceSearch) ||
        capability == typeof(IAlertFeature) || capability == typeof(IRadarFeature));

    public ConnectionAttention? ServiceAttention(IntegrationProviderChoice choice, ConnectionGroupRows? connections) =>
        connections is { Rows.Count: > 0 } && WeatherPlacesSection.IsWeatherCompanion(choice.Provider)
            ? new(choice.Configured ? "Off" : "Not configured", "Radar and alerts are unavailable for saved weather places.")
            : null;
    public ConnectionDetail AddAction => new("Save a weather place",
        [new OwnedConnectionControl<WeatherPlacesSettingsTab>("add-weather-place", new(ConnectionDetailKind.Add))]);
    public ConnectionDetail GroupDetail => new("Weather settings",
        [new OwnedConnectionControl<WeatherPlacesSettingsTab>("weather-settings", new(ConnectionDetailKind.Group))]);
    public IReadOnlyList<PaneControl> RowDetail(string itemId) =>
        [new OwnedConnectionControl<WeatherPlacesSettingsTab>($"place-{itemId}", new(ConnectionDetailKind.Row, itemId))];

    // Renaming a place and searching for one are forms that need the room.
    public PaneDetailPresentation Presentation(ConnectionSelection selection) =>
        selection.Kind == ConnectionDetailKind.Group ? PaneDetailPresentation.Sheet : PaneDetailPresentation.TallSheet;

    public async Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct)
    {
        var places = await user.WeatherPlaces.ListAsync(ct);
        var settings = (await user.SavedWeatherPlaces.ListAsync(ct)).ToDictionary(place => place.Location.Id);
        return ConnectionGroupRows.Saved([.. places.Select(place =>
        {
            var saved = settings.GetValueOrDefault(place.Id);
            var location = saved is null ? "Saved place" : WeatherFormat.PlaceName(new(saved.Location.Id, saved.Location.City,
                saved.Location.Region, saved.Location.Country, saved.Location.Latitude, saved.Location.Longitude));
            return new ConnectionRow(WeatherPaneView.FormatPlaceId(place.Id), place.Name,
                saved?.IsDefault is true ? $"Default · {location}" : location,
                saved?.ResumeRequired is true ? new("Forecast paused", "Resume forecasts for this saved place.") : null);
        })]);
    }
}
