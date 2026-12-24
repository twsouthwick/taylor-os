using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    internal const string SetupTitle = "Add a weather place";
    private const string SetupSection = "setup";
    public static PaneDestination Setup { get; } = new(PaneId, Section: SetupSection);
    internal static PaneDetailRoute SetupRoute { get; } = PaneDetailRoute.ForSection(SetupSection);

    private static readonly PaneDetailRoute[] Routes =
    [
        SetupRoute,
        new("places/{placeId}", PaneRouteParameter.Create<long>("placeId", TryParsePlaceId,
            (destination, id) => destination with { ItemId = FormatPlaceId(id) },
            destination => destination.ItemId))
    ];

    public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;

    /// <summary>Opens a saved place by its stable ID, which survives renaming and reordering.</summary>
    public static PaneDestination Place(long placeId) => new(PaneId, ItemId: FormatPlaceId(placeId));

    // Only the canonical decimal form is accepted, so each place has exactly one URL.
    internal static bool TryParsePlaceId(string segment, out long id) =>
        long.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out id) && FormatPlaceId(id) == segment;

    private static string FormatPlaceId(long id) => id.ToString(CultureInfo.InvariantCulture);

    public override string Id => PaneId;
    public override string Title => "Weather";
    public override string Icon => "☀";

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<WeatherTodayCard>("weather-today", PaneRegion.Side)];

    public static void RegisterServices(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITodaySetupSource, WeatherTodaySetup>());
}

public sealed class WeatherSetupUnavailableView() : UnavailableSetupView(new WeatherPaneView(),
    WeatherPaneView.SetupTitle, WeatherPaneView.SetupRoute);
