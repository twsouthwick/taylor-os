using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherTab : ControlPane
{
    [Inject] private IWeatherPaneInputs Inputs { get; set; } = default!;
    [Inject] private IAgentOrchestratorService Orchestrator { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<WeatherTab> Logger { get; set; } = default!;

    private IReadOnlyList<SavedWeatherPlace>? _places;
    private readonly Dictionary<long, PlaceWeather> _weather = [];
    private long? _selectedId, _preferredId, _rememberedId;
    private int _loadVersion;
    private bool _restored, _loadFailed, _writing, _searching, _searchFailed, _unitSaving;
    private string? _writeError, _notice;
    private string _query = "", _label = "";
    private IReadOnlyList<WeatherLocation>? _results;
    private TemperatureUnit _unit;
    private WorkItemProgress? _queuedRefresh;
    private string? _refreshFingerprint;
    private PaneDestination? _destination;
    private bool _routeApplied, _routed, _overviewRequested;
    private long? _routeId;
    private WeatherLocation? _setupSaved;
    private PaneDestination? _setupReturn;

    private SavedWeatherPlace? Selected => _places?.FirstOrDefault(place => place.Location.Id == _selectedId);

    // A place link resolves only against the owner's saved places; unknown and inaccessible places look the same.
    private bool RouteUnavailable => _routed && _places is not null && Selected is null && !_overviewRequested;

    private PaneNavigation? Navigator => Navigation is { Navigate.HasDelegate: true } navigation ? navigation : null;
    private bool IsSetup => _destination == WeatherPaneView.Setup;

    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RadarDelayedAfter = TimeSpan.FromMinutes(30);

    /// <summary>One saved place's latest readings and the live reads in flight for it.</summary>
    private sealed class PlaceWeather
    {
        public WeatherReport? Report;
        public bool WeatherFailed;
        public CancellationTokenSource? WeatherRequest;
        public AlertReport? Alerts;
        public bool AlertsFailed;
        public CancellationTokenSource? AlertsRequest;
        public RadarReport? Radar;
        public bool RadarFailed;
        public CancellationTokenSource? RadarRequest;

        public void Cancel()
        {
            WeatherRequest?.Cancel();
            AlertsRequest?.Cancel();
            RadarRequest?.Cancel();
        }
    }

    protected override string? RailSummary => Selected is { } selected ? Name(selected) : null;

    protected override async Task OnInitializedAsync()
    {
        Watch([WeatherPaneView.SavedPlacesChanged, WeatherPaneView.PreferencesChanged], LoadSavedAsync);
        Watch(WeatherPaneView.ReadingsChanged, LoadReadingsAsync);
        _refreshFingerprint = RefreshFingerprint();
        ApplyRoute();
        await LoadSavedAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        var wasSetup = IsSetup;
        ApplyRoute();
        // A refresh that changes state may have updated places this scope didn't hear about, such as after a reconnect.
        if (_queuedRefresh is { } queued && Context.WorkItems.Any(job => job.Id == queued.Id)) _queuedRefresh = null;
        var fingerprint = RefreshFingerprint();
        if (fingerprint == _refreshFingerprint && (!wasSetup || IsSetup)) return;
        _refreshFingerprint = fingerprint;
        if (_places is not null) await LoadReadingsAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        _ = UpdateFreshnessAsync();
        await RestoreLastViewedAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (IsSetup)
        {
            yield return PaneControl.For<PaneSetupHeader, string>("weather-setup", PaneRegion.Intro, WeatherPaneView.SetupTitle);
            if (_setupSaved is { } added)
            {
                yield return new PaneStateControl("weather-place-saved", PaneRegion.Top, PaneStateKind.Notice,
                    $"Saved {PlaceName(added)}. Open Weather to load the forecast.");
                yield return SetupLink("weather-read", PaneRegion.Top, $"Open weather for {PlaceName(added)}",
                    WeatherPaneView.Place(added.Id));
            }
            if (!_writing && _places is { Count: > 0 } && (_setupSaved is null || _setupReturn is not null))
            {
                yield return SetupLink("weather-return", PaneRegion.Intro, "Back to saved weather",
                    _setupReturn ?? new(WeatherPaneView.PaneId));
            }
            if (_places is null && !_loadFailed)
                yield return new PaneStateControl("weather-saved-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading saved places…");
            foreach (var control in Notices())
                yield return control;
            foreach (var control in SearchControls())
                yield return control;
            if (HasSearchCredit)
                yield return PaneControl.For<WeatherCredits, WeatherCreditsControl>("weather-credits", PaneRegion.Main,
                    new([], false, false, true));
            yield break;
        }

        var refresh = ActiveRefresh;
        if (refresh is not null)
            yield return new PaneTextControl("weather-refresh-progress", PaneRegion.CommandActions,
                refresh.Status == WorkItemStatus.Queued ? "Refresh queued…" : $"Refreshing… {refresh.Message}".TrimEnd(),
                "weather-refresh-progress", Announce: true);
        if (_places is { Count: > 0 })
            yield return new PaneButtonControl("weather-refresh", PaneRegion.CommandActions,
                new(refresh is null ? "Refresh" : "Refreshing…", Handle(RefreshAsync))
                {
                    AccessibleLabel = "Refresh weather, alerts and radar for all saved places",
                    Icon = "↻",
                    Kind = PaneActionKind.Refresh,
                    Busy = refresh is not null,
                });
        if (Navigation is not null)
            yield return SetupLink("weather-add-place", PaneRegion.CommandActions, WeatherPaneView.SetupTitle, WeatherPaneView.Setup);

        if (_places is { Count: > 0 } tabs)
            yield return PaneControl.For<WeatherPlaceTabs, WeatherTabsControl>("weather-places", PaneRegion.Top,
                new([.. tabs.Select(place => Tab(place, tabs))], _selectedId, Handle<long>(SelectTabAsync), Handle(ShowOverviewAsync))
                {
                    NoneSelected = RouteUnavailable,
                });
        foreach (var control in Notices())
            yield return control;
        if (refresh is null && LatestRefresh is { Status: WorkItemStatus.Failed or WorkItemStatus.Reconnect } failed)
            yield return new PaneStateControl("weather-refresh-failed", PaneRegion.Top, PaneStateKind.Error,
                $"Couldn't refresh weather. {failed.Message}".TrimEnd());

        if (_places is null && !_loadFailed)
            yield return new PaneStateControl("weather-saved-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading saved places…");
        if (_places is { Count: 0 } && !RouteUnavailable)
            yield return new PaneStateControl("weather-saved-empty", PaneRegion.Main, PaneStateKind.Empty,
                "No saved places yet. Search for a city or postal code to add one.");
        var now = Clock.GetUtcNow();
        WeatherCredit[] forecasts = [];
        var showAlertsCredit = false;
        var showRadarCredit = false;
        if (Selected is { } selected && _weather.TryGetValue(selected.Location.Id, out var weather))
        {
            var active = ActiveAlerts(weather.Alerts, now);
            foreach (var control in PlaceControls(selected, weather, active, now))
                yield return control;

            if (weather.Report is { Credit: { } credit } report && (report.Current is not null || report.Forecast is not null))
                forecasts = [credit];
            showAlertsCredit = weather.Alerts?.Coverage == AlertCoverage.Covered && (!weather.AlertsFailed || active.Count > 0);
            showRadarCredit = weather.Radar?.Coverage == RadarCoverage.Covered;
        }
        else if (RouteUnavailable)
        {
            yield return new PaneStateControl("weather-place-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "This place isn't available. It may have been removed.",
                Navigator is { } navigator ? new("Back to Weather", Bind(new PaneDestination(WeatherPaneView.PaneId),
                    navigator.Navigate.InvokeAsync)) : null);
        }
        else if (_places is { Count: > 0 } available)
        {
            yield return PaneControl.For<WeatherOverview, WeatherOverviewControl>("weather-overview", PaneRegion.Main,
                new([.. available.Select(place => OverviewPlace(place, available))], Handle<long>(SelectTabAsync)));
            forecasts = [.. available.Select(place => _weather[place.Location.Id].Report)
                .Where(report => report?.Current?.Temperature is not null)
                .Select(report => report?.Credit).OfType<WeatherCredit>().Distinct()];
            showAlertsCredit = available.Any(place => ActiveAlerts(_weather[place.Location.Id].Alerts, now).Count > 0);
        }

        yield return PaneControl.For<WeatherUnitPicker, WeatherUnitControl>("weather-units", PaneRegion.Main,
            new(_unit, _unitSaving || _places is null, Handle<TemperatureUnit>(SetUnitAsync)));
        foreach (var control in SearchControls())
            yield return control;
        if (forecasts.Length > 0 || showAlertsCredit || showRadarCredit || HasSearchCredit)
            yield return PaneControl.For<WeatherCredits, WeatherCreditsControl>("weather-credits", PaneRegion.Main,
                new(forecasts, showAlertsCredit, showRadarCredit, HasSearchCredit));
    }

    private bool HasSearchCredit => !_searching && !_searchFailed && _results is { Count: > 0 };

    private static PaneControl SetupLink(string id, PaneRegion region, string label, PaneDestination destination) =>
        PaneControl.For<PaneDestinationLink, (string, PaneDestination?)>(id, region, (label, destination));

    private IEnumerable<PaneControl> Notices()
    {
        if (_loadFailed)
            yield return new PaneStateControl("weather-saved-unavailable", PaneRegion.Top, PaneStateKind.Error,
                "Saved places are temporarily unavailable.", new("Try again", Handle(LoadSavedAsync)));
        if (_writeError is { } error)
            yield return new PaneStateControl("weather-write-error", PaneRegion.Top, PaneStateKind.Error, error);
        if (_notice is { } notice)
            yield return new PaneStateControl("weather-write-notice", PaneRegion.Top, PaneStateKind.Notice, notice);
    }

    private IEnumerable<PaneControl> PlaceControls(SavedWeatherPlace selected, PlaceWeather weather, IReadOnlyList<WeatherAlert> active,
        DateTimeOffset now)
    {
        var current = weather.Report?.Current;
        var forecast = weather.Report?.Forecast;
        var zone = forecast?.TimeZone;

        foreach (var control in AlertControls(selected, weather, zone, active, now))
            yield return control;

        if (weather.WeatherRequest is not null && weather.Report is null)
            yield return new PaneStateControl("weather-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading weather…");
        else if (weather.Report is not null && current is null)
            yield return new PaneStateControl("weather-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "Current conditions are unavailable for this place.");
        else if (weather.Report is null && weather.WeatherFailed)
            yield return new PaneStateControl("weather-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "Weather is temporarily unavailable for this place. Try Refresh shortly.");
        else if (weather.WeatherFailed)
            yield return new PaneStateControl("weather-refresh-failed", PaneRegion.Main, PaneStateKind.Notice,
                "Couldn't refresh. Showing the last available estimates.");

        yield return PaneControl.For<WeatherConditions, WeatherConditionsControl>("weather-conditions", PaneRegion.Main,
            new(Name(selected), current, current is not null && now - current.ModelTime >= StaleAfter)
            {
                Unit = _unit, TimeZone = zone,
                Today = forecast?.Days.FirstOrDefault(day => day.Date == DateOnly.FromDateTime(WeatherFormat.Local(now, forecast.TimeZone).DateTime)),
            });
        if (forecast is not null && weather.Report is { } report)
            yield return PaneControl.For<WeatherForecastView, WeatherForecastControl>("weather-forecast", PaneRegion.Main,
                new(forecast, report.RetrievedAt, now - report.RetrievedAt >= StaleAfter, _unit) { Now = now });
        else if (weather.Report is not null)
            yield return new PaneStateControl("weather-forecast-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "The forecast is unavailable for this place.");
        foreach (var control in RadarControls(selected, weather, zone))
            yield return control;
        yield return PaneControl.For<WeatherPlaceEditor, WeatherEditorControl>("weather-edit-place", PaneRegion.Main,
            new(selected.Location.Id, Name(selected), _label, _writing || _loadFailed, selected.IsDefault,
                Handle<string>(label => { _label = label; return Task.CompletedTask; }),
                Bind(selected.Location.Id, RenameAsync),
                Bind(selected.Location.Id, id => UpdateAsync(() => Inputs.SetDefaultAsync(id, Lifetime), "Default place updated.")),
                Bind(selected, RemoveAsync)));
    }

    private IEnumerable<PaneControl> SearchControls()
    {
        yield return PaneControl.For<WeatherPlaceSearch, WeatherSearchControl>("weather-search", PaneRegion.Main,
            new(_query, _searching, Handle<string>(query => { _query = query; return Task.CompletedTask; }), Handle(SearchAsync)));
        if (_searchFailed)
            yield return new PaneStateControl("weather-search-error", PaneRegion.Main, PaneStateKind.Error,
                "Place search is temporarily unavailable. Try again shortly.");
        else if (_searching)
            yield return new PaneStateControl("weather-searching", PaneRegion.Main, PaneStateKind.Loading, "Searching places…");
        else if (_results is { Count: 0 })
            yield return new PaneStateControl("weather-no-results", PaneRegion.Main, PaneStateKind.Notice,
                "No places found. Try a different city or postal code.");
        else if (_results is { Count: > 0 } results)
            yield return new PaneListControl("weather-search-results", PaneRegion.Main, "Choose a search result", "weather-results-title",
                results.Select(location =>
                {
                    var saved = _places?.Any(place => place.Location.Id == location.Id) == true;
                    return new PaneListRow(location.Id, PlaceName(location), Actions:
                        [new(saved ? "Saved" : "Save place", Bind(location, SaveAsync))
                        {
                            AccessibleLabel = saved ? $"{PlaceName(location)} is saved" : $"Save {PlaceName(location)}",
                            Disabled = _writing || saved || _places is null || _loadFailed,
                        }]);
                }).ToArray());
    }

    private static IEnumerable<PaneControl> AlertControls(SavedWeatherPlace selected, PlaceWeather weather, TimeZoneInfo? zone,
        IReadOnlyList<WeatherAlert> active, DateTimeOffset now)
    {
        var alerts = weather.Alerts;
        // After a failed read, an empty list would read as an all-clear, so show the feed as unavailable instead.
        if (alerts is null || weather.AlertsFailed && alerts.Coverage == AlertCoverage.Covered && active.Count == 0)
        {
            if (weather.AlertsRequest is not null)
                yield return new PaneStateControl("weather-alerts-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading weather alerts…");
            else if (weather.AlertsFailed)
                yield return new PaneStateControl("weather-alerts-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                    "Weather alerts are temporarily unavailable. Try Refresh shortly.");
            yield break;
        }

        if (weather.AlertsFailed)
            yield return new PaneStateControl("weather-alerts-refresh-failed", PaneRegion.Main, PaneStateKind.Notice,
                "Couldn't refresh weather alerts. Showing alerts from the last check that haven't expired.");
        if (alerts.Coverage == AlertCoverage.NotCovered)
        {
            yield return new PaneStateControl("weather-alerts-no-coverage", PaneRegion.Main, PaneStateKind.Notice,
                "Official alerts aren't available for this place. NWS alerts cover only the United States and its territories.");
            yield break;
        }
        if (active.Count == 0)
        {
            yield return new PaneTextControl("weather-alerts-none", PaneRegion.Main,
                $"No active alerts for {Name(selected)}.", "weather-alerts-none");
            yield break;
        }

        yield return PaneControl.For<WeatherAlertsView, WeatherAlertsControl>("weather-alerts", PaneRegion.Main,
            new(Name(selected), active, alerts.RetrievedAt, now) { TimeZone = zone });
    }

    private IEnumerable<PaneControl> RadarControls(SavedWeatherPlace selected, PlaceWeather weather, TimeZoneInfo? zone)
    {
        var radar = weather.Radar;
        if (radar is null)
        {
            if (weather.RadarRequest is not null)
                yield return new PaneStateControl("weather-radar-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading radar…");
            else if (weather.RadarFailed)
                yield return new PaneStateControl("weather-radar-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                    "Radar is temporarily unavailable. Try Refresh shortly.");
            yield break;
        }

        if (weather.RadarFailed)
            yield return new PaneStateControl("weather-radar-refresh-failed", PaneRegion.Main, PaneStateKind.Notice,
                "Couldn't refresh radar. Showing the last available frames.");
        if (radar.Coverage == RadarCoverage.NotCovered)
        {
            yield return new PaneStateControl("weather-radar-no-coverage", PaneRegion.Main, PaneStateKind.Notice,
                "Radar isn't available for this place. NOAA/NWS radar covers only the United States and its territories.");
            yield break;
        }

        var latest = radar.Frames.Count > 0 ? radar.Frames[^1].CapturedAt : (DateTimeOffset?)null;
        yield return PaneControl.For<WeatherRadarView, WeatherRadarControl>("weather-radar", PaneRegion.Main,
            new(selected.Location.Id, Name(selected), radar)
            {
                TimeZone = zone,
                IsStale = latest is { } time && Clock.GetUtcNow() - time >= RadarDelayedAfter,
            });
    }

    private WeatherPlaceTab Tab(SavedWeatherPlace place, IReadOnlyList<SavedWeatherPlace> places)
    {
        var active = _weather.TryGetValue(place.Location.Id, out var weather)
            ? ActiveAlerts(weather.Alerts, Clock.GetUtcNow()) : [];
        return new(place.Location.Id, TabName(place, places), FullName(place),
            place.IsDefault, active.Count, active.Count > 0 ? active.Max(alert => alert.Severity) : null);
    }

    private WeatherOverviewPlace OverviewPlace(SavedWeatherPlace place, IReadOnlyList<SavedWeatherPlace> places)
    {
        var weather = _weather[place.Location.Id];
        var now = Clock.GetUtcNow();
        var current = weather.Report?.Current;
        var active = ActiveAlerts(weather.Alerts, now);
        return new(place.Location, TabName(place, places), FullName(place), WeatherFormat.Temperature(current?.Temperature, _unit),
            current?.Temperature is not null && now - current.ModelTime >= StaleAfter,
            active.Count > 0 ? active[0].Severity : null);
    }

    private static IReadOnlyList<WeatherAlert> ActiveAlerts(AlertReport? report, DateTimeOffset now) =>
        report is null ? [] : [.. report.Alerts.Where(alert => alert.IsActive(now)).OrderByDescending(alert => alert.Severity)];

    private static string Name(SavedWeatherPlace place) => place.Label ?? PlaceName(place.Location);

    private static string FullName(SavedWeatherPlace place) =>
        place.Label is { } label ? $"{label} ({PlaceName(place.Location)})" : PlaceName(place.Location);

    // Tabs show the city alone and add the region only when another unlabeled place has the same city name.
    private static string TabName(SavedWeatherPlace place, IReadOnlyList<SavedWeatherPlace> places)
    {
        if (place.Label is { } label) return label;
        var location = place.Location;
        var shared = places.Any(other => other.Label is null && other.Location.Id != location.Id
            && string.Equals(other.Location.City, location.City, StringComparison.CurrentCultureIgnoreCase));
        return shared && !string.IsNullOrWhiteSpace(location.Region) ? $"{location.City}, {location.Region}" : location.City;
    }

    private static string PlaceName(WeatherLocation location) => string.Join(", ",
        new[] { location.City, location.Region, location.Country }
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase));

    private IEnumerable<WorkItemProgress> RefreshJobs => Context.WorkItems
        .Where(job => job.Kind == WeatherPaneView.RefreshKind)
        .Concat(_queuedRefresh is { } queued && Context.WorkItems.All(job => job.Id != queued.Id) ? [queued] : []);

    private WorkItemProgress? ActiveRefresh => RefreshJobs.FirstOrDefault(job => !job.IsTerminal);

    private WorkItemProgress? LatestRefresh => RefreshJobs.MaxBy(job => job.UpdatedAt);

    private string RefreshFingerprint() => string.Join(';', Context.WorkItems.Where(job => job.Kind == WeatherPaneView.RefreshKind)
        .Select(job => $"{job.Id}:{job.Status}:{job.PercentComplete}"));

    private async Task RefreshAsync()
    {
        if (ActiveRefresh is not null) return;
        _writeError = null;
        try
        {
            _queuedRefresh = await Orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"),
                WeatherPaneView.RefreshSource, WeatherPaneView.RefreshTitle, Kind: WeatherPaneView.RefreshKind), Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException || Failures.IsTransient(ex))
        {
            Logger.LogWarning("Cannot queue a weather refresh ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested) _writeError = "Couldn't start a weather refresh. Try again.";
        }
    }

    private async Task LoadSavedAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var places = await Inputs.ListAsync(Lifetime);
            var unit = await Inputs.ReadUnitAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;

            _unit = unit;
            var selectDefault = _places is null || _selectedId is not null;
            var previous = Selected;
            _places = places;
            _loadFailed = false;
            foreach (var removed in _weather.Keys.Where(id => places.All(place => place.Location.Id != id)).ToArray())
            {
                _weather[removed].Cancel();
                _weather.Remove(removed);
            }
            foreach (var place in places)
                _weather.TryAdd(place.Location.Id, new());

            // Without a default place, Weather opens on the Overview rather than a remembered place.
            // A place link takes precedence over the remembered and default places.
            var remembered = places.Any(place => place.IsDefault) ? _rememberedId : null;
            var next = places.FirstOrDefault(place => place.Location.Id == _preferredId)
                ?? (_routed ? places.FirstOrDefault(place => place.Location.Id == _routeId)
                    : Selected ?? places.FirstOrDefault(place => place.Location.Id == remembered)
                        ?? (selectDefault ? places.FirstOrDefault(place => place.IsDefault) : null));
            _preferredId = _rememberedId = null;
            if (_selectedId != next?.Location.Id)
                Show(next);
            else if (_label == (previous?.Label ?? ""))
                _label = next?.Label ?? "";

            await LoadReadingsAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load saved weather places ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }

    /// <summary>Applies each place's latest readings, then reads the selected place directly for whatever it still lacks.</summary>
    private async Task LoadReadingsAsync()
    {
        if (IsSetup || _places is not { } places) return;
        foreach (var place in places)
        {
            PlaceReadings latest;
            try
            {
                latest = await Inputs.ReadLatestAsync(place.Location, Lifetime);
            }
            catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
            {
                return;
            }
            if (!_weather.TryGetValue(place.Location.Id, out var weather)) continue;
            Apply(weather, latest);
        }
        if (Selected is { } selected) ReadMissing(selected);
    }

    // A newer reading from the refresh job replaces the place's report, so a pending live read can't overwrite it later.
    private static void Apply(PlaceWeather weather, PlaceReadings latest)
    {
        if (latest.Weather is { } report && !ReferenceEquals(report, weather.Report))
        {
            weather.WeatherRequest = Supersede(weather.WeatherRequest);
            (weather.Report, weather.WeatherFailed) = (report, latest.WeatherFailed);
        }
        else if (latest.WeatherFailed && weather.WeatherRequest is null)
            weather.WeatherFailed = true;
        if (latest.Alerts is { } alerts && !ReferenceEquals(alerts, weather.Alerts))
        {
            weather.AlertsRequest = Supersede(weather.AlertsRequest);
            (weather.Alerts, weather.AlertsFailed) = (alerts, latest.AlertsFailed);
        }
        else if (latest.AlertsFailed && weather.AlertsRequest is null)
            weather.AlertsFailed = true;
        if (latest.Radar is { } radar && !ReferenceEquals(radar, weather.Radar))
        {
            weather.RadarRequest = Supersede(weather.RadarRequest);
            (weather.Radar, weather.RadarFailed) = (radar, latest.RadarFailed);
        }
        else if (latest.RadarFailed && weather.RadarRequest is null)
            weather.RadarFailed = true;
    }

    private static CancellationTokenSource? Supersede(CancellationTokenSource? request)
    {
        request?.Cancel();
        return null;
    }

    private void Show(SavedWeatherPlace? place)
    {
        _selectedId = place?.Location.Id;
        _label = place?.Label ?? "";
    }

    private async Task SelectTabAsync(long id)
    {
        if (_places?.FirstOrDefault(place => place.Location.Id == id) is not { } place) return;
        if (id != _selectedId) Show(place);
        ReadMissing(place);
        if (Navigator is { } navigator) await navigator.Navigate.InvokeAsync(WeatherPaneView.Place(id));
        await SaveLastViewedAsync(id);
    }

    private async Task ShowOverviewAsync()
    {
        if (_selectedId is not null) Show(null);
        if (_routed && Navigator is { } navigator)
        {
            _overviewRequested = true;
            await navigator.Navigate.InvokeAsync(new PaneDestination(WeatherPaneView.PaneId));
        }
    }

    /// <summary>
    /// Selects the place named by the current link. On a later return to <c>/weather</c>, such as with Back, the pane shows the
    /// default place as it does when opened, or the Overview when that's what was chosen.
    /// </summary>
    private void ApplyRoute()
    {
        var destination = Navigation?.Current is { PaneId: WeatherPaneView.PaneId } current ? current : null;
        if (_routeApplied && destination == _destination) return;
        var arrival = _routeApplied;
        var overview = _overviewRequested;
        var previous = _destination;
        var wasSetup = IsSetup;
        _routeApplied = true;
        _destination = destination;
        _overviewRequested = false;
        if (IsSetup)
        {
            _setupReturn = previous;
            _setupSaved = null;
            _notice = _writeError = null;
            _results = null;
            _searchFailed = false;
            return;
        }
        if (wasSetup)
        {
            _notice = _writeError = null;
            _results = null;
            _searchFailed = false;
        }

        SavedWeatherPlace? next;
        if (destination?.ItemId is { } item)
        {
            _routed = true;
            _routeId = WeatherPaneView.TryParsePlaceId(item, out var id) ? id : null;
            _preferredId = null;
            next = _places?.FirstOrDefault(place => place.Location.Id == _routeId);
        }
        else
        {
            _routed = false;
            _routeId = null;
            if (!arrival) return;
            next = overview ? null : _places?.FirstOrDefault(place => place.IsDefault);
        }

        if (_places is null) return;
        if (next?.Location.Id != _selectedId) Show(next);
        // Leaving setup loads cached readings before issuing any live requests.
        if (!wasSetup && next is not null) ReadMissing(next);
    }

    /// <summary>
    /// Reads the place's forecast, alerts and radar directly when it has no reading of that kind yet. Each renders when it
    /// arrives; none delays the others.
    /// </summary>
    private void ReadMissing(SavedWeatherPlace place)
    {
        if (IsSetup || !_restored || !_weather.TryGetValue(place.Location.Id, out var weather)) return;
        if (weather.Report is null && weather.WeatherRequest is null && !weather.WeatherFailed)
            _ = ReadInBackgroundAsync(() => ReadWeatherAsync(place, weather));
        if (weather.Alerts is null && weather.AlertsRequest is null && !weather.AlertsFailed)
            _ = ReadInBackgroundAsync(() => ReadAlertsAsync(place, weather));
        if (weather.Radar is null && weather.RadarRequest is null && !weather.RadarFailed)
            _ = ReadInBackgroundAsync(() => ReadRadarAsync(place, weather));
    }

    private string? LastViewedKey => Context.OwnerId is { } owner ? $"tayos.weather.place.{owner:N}" : null;

    private async Task RestoreLastViewedAsync()
    {
        try
        {
            if (LastViewedKey is { } key
                && long.TryParse(await Js.InvokeAsync<string?>("localStorage.getItem", Lifetime, key), out var id))
            {
                // Saved places may still be loading; the load then selects the remembered place.
                if (_places is null)
                    _rememberedId ??= id;
                else if (!_routed && _places.Any(place => place.IsDefault)
                    && _places.FirstOrDefault(place => place.Location.Id == id) is { } place && id != _selectedId)
                    Show(place);
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException
            or OperationCanceledException or TaskCanceledException)
        {
            Logger.LogDebug("Could not restore the last viewed weather place ({FailureType}).", ex.GetType().Name);
        }
        _restored = true;
        if (Lifetime.IsCancellationRequested) return;
        if (Selected is { } selected) ReadMissing(selected);
        StateHasChanged();
    }

    private async Task SaveLastViewedAsync(long id)
    {
        if (LastViewedKey is not { } key) return;
        try
        {
            await Js.InvokeVoidAsync("localStorage.setItem", Lifetime, key, id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException or TaskCanceledException)
        {
            Logger.LogDebug("Could not save the last viewed weather place ({FailureType}).", ex.GetType().Name);
        }
    }

    private async Task ReadInBackgroundAsync(Func<Task> read)
    {
        await read();
        if (!Lifetime.IsCancellationRequested) StateHasChanged();
    }

    private Task ReadAlertsAsync(SavedWeatherPlace place, PlaceWeather weather) => ReadAsync(
        () => weather.AlertsRequest, request => weather.AlertsRequest = request,
        ct => Inputs.ReadAlertsAsync(place.Location, ct), report => (weather.Alerts, weather.AlertsFailed) = (report, false),
        ex =>
        {
            if (ex is not AlertsUnavailableException)
                Logger.LogWarning("Cannot read weather alerts ({FailureType}).", ex.GetType().Name);
            weather.AlertsFailed = true;
            return true;
        });

    private Task ReadRadarAsync(SavedWeatherPlace place, PlaceWeather weather) => ReadAsync(
        () => weather.RadarRequest, request => weather.RadarRequest = request,
        // A successful read starts a new image load attempt even when the URLs are unchanged.
        ct => Inputs.ReadRadarAsync(place.Location, ct), report => (weather.Radar, weather.RadarFailed) = (report with { }, false),
        ex =>
        {
            if (ex is not RadarUnavailableException)
                Logger.LogWarning("Cannot read radar ({FailureType}).", ex.GetType().Name);
            weather.RadarFailed = true;
            return true;
        });

    private Task ReadWeatherAsync(SavedWeatherPlace place, PlaceWeather weather) => ReadAsync(
        () => weather.WeatherRequest, request => weather.WeatherRequest = request,
        ct => Inputs.ReadWeatherAsync(place.Location, ct), report => (weather.Report, weather.WeatherFailed) = (report, false),
        ex =>
        {
            if (ex is not WeatherUnavailableException) return false;
            weather.WeatherFailed = true;
            return true;
        });

    /// <summary>Runs one live read for a place, discarding it if a newer read replaces it or the pane closes.</summary>
    private async Task ReadAsync<T>(Func<CancellationTokenSource?> current, Action<CancellationTokenSource?> track,
        Func<CancellationToken, Task<T>> read, Action<T> succeeded, Func<Exception, bool> failed)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        current()?.Cancel();
        track(request);
        StateHasChanged();
        try
        {
            var report = await read(request.Token);
            if (!request.IsCancellationRequested) succeeded(report);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (!request.IsCancellationRequested && failed(ex)) { }
        finally
        {
            if (ReferenceEquals(current(), request)) track(null);
        }
    }

    private async Task SearchAsync()
    {
        if (_searching || _writing) return;
        _setupSaved = null;
        _writeError = null;
        var query = _query.Trim();
        _results = null;
        _searchFailed = false;
        if (query.Length is < 2 or > WeatherPlaceSearch.MaxQueryLength)
        {
            _notice = $"Enter a city or postal code (2–{WeatherPlaceSearch.MaxQueryLength} characters).";
            return;
        }

        _notice = null;
        _searching = true;
        try
        {
            var results = await Inputs.SearchAsync(query, Lifetime);
            if (!Lifetime.IsCancellationRequested) _results = results;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (WeatherUnavailableException)
        {
            if (!Lifetime.IsCancellationRequested) _searchFailed = true;
        }
        finally
        {
            _searching = false;
        }
    }

    private async Task SaveAsync(WeatherLocation location)
    {
        var origin = _destination;
        var fromSetup = IsSetup;
        var saved = false;
        await WriteAsync(async () =>
        {
            _setupSaved = null;
            switch (await Inputs.SaveAsync(location, Lifetime))
            {
                case SaveWeatherPlaceResult.Saved:
                    if (fromSetup)
                    {
                        if (!Lifetime.IsCancellationRequested && _destination == origin)
                            _setupSaved = location;
                    }
                    else
                    {
                        _preferredId = location.Id;
                        _notice = "Place saved.";
                    }
                    saved = true;
                    break;
                case SaveWeatherPlaceResult.AlreadySaved:
                    _notice = "That place is already saved.";
                    break;
                case SaveWeatherPlaceResult.LimitReached:
                    _writeError = "Your saved places are full. Remove one before adding another.";
                    break;
            }
        });
        // The new place is shown, so its link replaces the one in the address bar.
        if (!fromSetup && saved && _selectedId == location.Id)
            await NavigateFromAsync(origin, WeatherPaneView.Place(location.Id));
    }

    // Follows up an action only while the pane is open and nothing has navigated since it started.
    private Task NavigateFromAsync(PaneDestination? origin, PaneDestination destination) =>
        !Lifetime.IsCancellationRequested && _destination == origin && Navigator is { } navigator
            ? navigator.Navigate.InvokeAsync(destination)
            : Task.CompletedTask;

    private async Task SetUnitAsync(TemperatureUnit unit)
    {
        if (_unitSaving || unit == _unit) return;
        var previous = _unit;
        _unit = unit;
        _unitSaving = true;
        _writeError = null;
        try
        {
            await Inputs.SetUnitAsync(unit, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot save the weather unit ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested)
            {
                _unit = previous;
                _writeError = "Couldn't save your units. Try again.";
            }
        }
        finally
        {
            _unitSaving = false;
        }
    }

    private Task RenameAsync(long id)
    {
        var label = _label.Trim();
        if (label.Length > SavedWeatherPlace.MaxLabelLength)
        {
            _writeError = $"Enter a label up to {SavedWeatherPlace.MaxLabelLength} characters.";
            return Task.CompletedTask;
        }
        return UpdateAsync(() => Inputs.RenameAsync(id, label, Lifetime), "Place name updated.");
    }

    private async Task RemoveAsync(SavedWeatherPlace place)
    {
        var id = place.Location.Id;
        var origin = _destination;
        var leaveLink = false;
        await UpdateAsync(async () =>
        {
            if (!await Inputs.RemoveAsync(id, Lifetime)) return false;
            // Removing the linked place returns to Weather rather than showing its link as unavailable.
            if (_routed && _routeId == id)
            {
                (_routed, _routeId, leaveLink) = (false, null, true);
            }
            return true;
        }, !place.IsDefault ? "Place removed."
            : _places?.Count == 1 ? "Default place removed. Save another place to set a new default."
            : "Default place removed.");
        if (leaveLink)
            await NavigateFromAsync(origin, new PaneDestination(WeatherPaneView.PaneId));
    }

    private Task UpdateAsync(Func<Task<bool>> update, string success) => WriteAsync(async () =>
    {
        if (await update())
            _notice = success;
        else
            _writeError = "This place is no longer saved.";
    });

    private async Task WriteAsync(Func<Task> write)
    {
        if (_writing) return;
        _writing = true;
        _writeError = _notice = null;
        try
        {
            await write();
            if (!Lifetime.IsCancellationRequested) await LoadSavedAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot update saved weather places ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested) _writeError = "Couldn't update saved places. Try again.";
        }
        finally
        {
            _writing = false;
        }
    }

    private bool IsStoreFailure(Exception ex) => Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex);

    private async Task UpdateFreshnessAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), Clock);
        try
        {
            while (await timer.WaitForNextTickAsync(Lifetime))
                await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
    }
}
