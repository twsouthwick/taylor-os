using TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPlacesSection : SettingsSectionView<WeatherPlacesSettingsTab>
{
    public const string SectionId = "weather";

    public override string Id => SectionId;
    public override string Title => "Weather places";
    public override string Icon => "☀";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Any<IWeatherPlace>(WeatherPaneView.RefreshPlacesAsync);

    public override IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } =
    [
        new("{placeId}", PaneRouteParameter.Create<long>("placeId", WeatherPaneView.TryParsePlaceId,
            (destination, id) => destination with { ItemId = WeatherPaneView.FormatPlaceId(id) },
            destination => destination.ItemId))
    ];

    public override IEnumerable<PaneControl> SetupActions =>
        [new PaneButtonControl("add-weather-place", PaneRegion.Main, new("Add a weather place", default) { Href = $"./settings/{SectionId}", SameTab = true })];

    internal static PaneDestination Destination(long? id = null) =>
        SettingsPaneView.Destination(SectionId, id is { } place ? WeatherPaneView.FormatPlaceId(place) : null);
}
