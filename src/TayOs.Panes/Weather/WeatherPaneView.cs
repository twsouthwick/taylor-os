using System.Globalization;
using TayOs.Models;
using TayOs.Services;
using TayOs.Weather;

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

    internal static WorkItemProgress? ActiveRefresh(IEnumerable<WorkItemProgress> jobs) =>
        jobs.FirstOrDefault(job => job.Kind == RefreshKind && !job.IsTerminal);

    internal static Task<WorkItemProgress> QueueRefreshAsync(IAgentOrchestratorService jobs, CancellationToken ct) =>
        jobs.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), RefreshSource, RefreshTitle, Kind: RefreshKind), ct);

    public const string PaneId = "weather";

    private static readonly PaneDetailRoute[] Routes =
    [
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

    internal static string FormatPlaceId(long id) => id.ToString(CultureInfo.InvariantCulture);

    internal static Task RefreshPlacesAsync(ITayOsUser user, CancellationToken ct) => user.WeatherPlaces.ListAsync(ct);

    public override string Id => PaneId;
    public override string Title => "Weather";
    public override string Icon => "☀";

    public PaneVisibility Visibility => PaneVisibility.WhenUserHas<IWeatherPlace>(RefreshPlacesAsync);
    public PaneDestination? SetupDestination => SettingsPaneView.Destination(WeatherPlacesSection.SectionId);

    public IEnumerable<PaneControl> TodayControls => [PaneControl.For<WeatherTodayCard>("weather-today", PaneRegion.Side)];
}
