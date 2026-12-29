using Microsoft.AspNetCore.Http.Features;
using TayOs.Models;
using TayOs.Services;
using TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherConnections : IConnectionGroup
{
    public string Id => WeatherPlacesSection.SectionId;
    public string Title => "Weather places";
    public string Icon => "☀";
    public IReadOnlyList<ChangeTopic> ChangeTopics =>
        [WeatherPaneView.SavedPlacesChanged, WeatherPaneView.PreferencesChanged, IUserProviders.Changed, IIntegrationProviderFeatures.Changed];
    public bool ClaimsService(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
        capability == typeof(IForecastFeature) || capability == typeof(IWeatherPlaceSearch) ||
        capability == typeof(IAlertFeature) || capability == typeof(IRadarFeature));

    public ConnectionAttention? ServiceAttention(ITayOsUser user, IntegrationProviderChoice choice)
    {
        if (!WeatherPlacesSection.IsWeatherCompanion(choice.Provider))
            return null;

        var places = user.Features.GetAll<IWeatherPlace>();
        var capabilities = choice.Provider.Capabilities;
        var radar = capabilities.Contains(typeof(IRadarFeature))
            && places.Any(place => place.Features.Get<IRadarFeature>() is not null);
        var alerts = capabilities.Contains(typeof(IAlertFeature))
            && places.Any(place => place.Features.Get<IAlertFeature>() is not null);
        var label = choice.Configured ? "Off" : "Not configured";
        return (radar, alerts) switch
        {
            (true, true) => new(label, "Radar and alerts are unavailable for saved weather places."),
            (true, false) => new(label, "Radar is unavailable for saved weather places."),
            (false, true) => new(label, "Alerts are unavailable for saved weather places."),
            _ => null,
        };
    }
    public ConnectionDetail AddAction => new("Save a weather place",
        [new OwnedConnectionControl<WeatherPlacesSettingsTab>("add-weather-place", new(ConnectionDetailKind.Add))]);
    public string AddDescription => "See forecasts for a place you care about.";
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
