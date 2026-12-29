using TayOs.Models;
using TayOs.Services;
using TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPlacesSection : SettingsSectionView<WeatherPlacesSettingsTab>, IOnboardingSource
{
    public const string SectionId = "weather";
    private static string Href => ConnectionRoutes.Href(AddDestination);
    private static string ManageHref => ConnectionRoutes.Href(Destination());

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
                { Href = ManageHref, SameTab = true };
        public PaneButton? NextStep => sections.Any(section => section.Id == SectionId)
            ? new("Add a place", default) { Href = Href, SameTab = true }
            : null;
    }

    public override string Id => SectionId;
    public override string Title => "Weather places";
    public override string ConnectionGroup => SectionId;
    public override string Summary => "Manage saved places and weather units";
    public override string Icon => "☀";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Any<IWeatherPlace>(WeatherPaneView.RefreshPlacesAsync);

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

    /// <summary>A saved place in Connections, or the Weather places group and its settings.</summary>
    internal static PaneDestination Destination(long? id = null) => id is { } place
        ? ConnectionRoutes.Item(SectionId, WeatherPaneView.FormatPlaceId(place))
        : ConnectionRoutes.Group(SectionId);

    internal static PaneDestination AddDestination => ConnectionRoutes.Add(SectionId);
}
