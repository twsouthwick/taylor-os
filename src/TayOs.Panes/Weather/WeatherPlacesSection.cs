using TayOs.Models;
using TayOs.Services;
using TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPlacesSection : SettingsSectionView<WeatherPlacesSettingsTab>, IOnboardingSource
{
    public const string SectionId = "weather";
    private const string Href = "./" + SettingsPaneView.PaneId + "/" + SectionId;

    public sealed class Group(IEnumerable<ISettingsSection> sections) : IProviderGroup
    {
        public string Id => SectionId;
        public string Title => "Weather";
        public string Description => "Get forecasts and severe weather information for saved places.";
        public bool Claims(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
            capability == typeof(IForecastFeature) || capability == typeof(IWeatherPlaceSearch) ||
            capability == typeof(IAlertFeature) || capability == typeof(IRadarFeature));
        public bool ManagesSetup(IntegrationProvider provider) => IsWeatherCompanion(provider);
        public PaneButton? Configure(IntegrationProvider provider) => NextStep is null ? null
            : new(IsWeatherCompanion(provider) ? "Manage radar and alerts" : "Manage weather places", default)
                { Href = Href, SameTab = true };
        public PaneButton? NextStep => sections.Any(section => section.Id == SectionId)
            ? new("Add a place", default) { Href = Href, SameTab = true }
            : null;
    }

    public override string Id => SectionId;
    public override string Title => "Weather places";
    public override string ProviderGroup => SectionId;
    public override string Summary => "Manage saved places and weather units";
    public override string Icon => "☀";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Any<IWeatherPlace>(WeatherPaneView.RefreshPlacesAsync);

    public override IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } =
    [
        new("{placeId}", PaneRouteParameter.Create<long>("placeId", WeatherPaneView.TryParsePlaceId,
            (destination, id) => destination with { ItemId = WeatherPaneView.FormatPlaceId(id) },
            destination => destination.ItemId))
    ];

    public override IEnumerable<PaneControl> SetupActions =>
        [new PaneButtonControl("add-weather-place", PaneRegion.Main, new("Add a weather place", default) { Href = Href, SameTab = true })];

    IReadOnlyList<ChangeTopic> IOnboardingSource.ChangeTopics => [WeatherPaneView.SavedPlacesChanged];

    public async Task<OnboardingContribution> ReadOnboardingAsync(ITayOsUser user, IReadOnlyList<IntegrationProviderChoice> providers,
        string returnPath, CancellationToken ct)
    {
        var places = await user.WeatherPlaces.ListAsync(ct);
        return new(places.Count, OnboardingCard.ForProviders("add-weather-place", "Save a weather place",
            "See conditions and forecasts for a place you care about at a glance.",
            new("Add a weather place", default) { Href = Href, SameTab = true },
            SearchProviders(providers)));
    }

    internal static IEnumerable<IntegrationProviderChoice> SearchProviders(IEnumerable<IntegrationProviderChoice> providers) =>
        providers.Where(choice => choice.Provider.SetupCapabilities.Contains(typeof(IWeatherPlaceSearch)));

    internal static bool IsWeatherCompanion(IntegrationProvider provider) => provider.RequiresSetup
        && provider.Capabilities.Any(capability => capability == typeof(IAlertFeature) || capability == typeof(IRadarFeature));

    internal static PaneDestination Destination(long? id = null) =>
        SettingsPaneView.Destination(SectionId, id is { } place ? WeatherPaneView.FormatPlaceId(place) : null);
}
