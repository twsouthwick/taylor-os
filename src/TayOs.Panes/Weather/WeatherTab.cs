using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherTab : ControlPane
{
    [Inject] private IWeatherPaneInputs Inputs { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<WeatherTab> Logger { get; set; } = default!;

    private IReadOnlyList<SavedWeatherPlace>? _places;
    private long? _selectedId, _preferredId;
    private int _loadVersion;
    private bool _loadFailed, _writing, _searching, _searchFailed, _weatherFailed, _unitSaving;
    private string? _writeError, _notice;
    private string _query = "", _label = "";
    private IReadOnlyList<WeatherLocation>? _results;
    private WeatherReport? _report;
    private TemperatureUnit _unit;
    private CancellationTokenSource? _weatherRequest;
    private RadarReport? _radar;
    private CancellationTokenSource? _radarRequest, _playback;
    private bool _radarFailed;
    private int _radarFrame;
    private AlertReport? _alerts;
    private CancellationTokenSource? _alertsRequest;
    private bool _alertsFailed;

    private SavedWeatherPlace? Selected => _places?.FirstOrDefault(place => place.Location.Id == _selectedId);

    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RadarDelayedAfter = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(700);

    protected override PaneArrangement Arrangement => PaneArrangement.Overview;

    protected override async Task OnInitializedAsync()
    {
        Watch([WeatherPaneView.SavedPlacesChanged, WeatherPaneView.PreferencesChanged], LoadSavedAsync);
        await LoadSavedAsync();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender) _ = UpdateFreshnessAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
            yield return new PaneStateControl("weather-saved-unavailable", PaneRegion.Top, PaneStateKind.Error,
                "Saved places are temporarily unavailable.", new("Try again", Handle(LoadSavedAsync)));
        if (_writeError is { } error)
            yield return new PaneStateControl("weather-write-error", PaneRegion.Top, PaneStateKind.Error, error);
        if (_notice is { } notice)
            yield return new PaneStateControl("weather-write-notice", PaneRegion.Top, PaneStateKind.Notice, notice);

        if (_places is null && !_loadFailed)
            yield return new PaneStateControl("weather-saved-loading", PaneRegion.Primary, PaneStateKind.Loading, "Loading saved places…");
        if (_places is { Count: 0 })
            yield return new PaneStateControl("weather-saved-empty", PaneRegion.Primary, PaneStateKind.Empty, "No saved places yet. Search for a city or postal code to add one.");
        if (_places is { Count: > 0 } places)
        {
            yield return new PaneListControl("weather-saved", PaneRegion.Primary, "Saved places", "weather-saved-title",
                places.Select(place => new PaneListRow(place.Location.Id, place.Label ?? place.Location.City,
                    PlaceName(place.Location), Status: place.IsDefault ? new("Default", StatusTone.Accent) : null,
                    Actions: [new("View weather", Bind(place, SelectAsync))
                    {
                        AccessibleLabel = $"View weather for {place.Label ?? PlaceName(place.Location)}",
                        Disabled = place.Location.Id == _selectedId,
                    }])).ToArray());
            yield return Attribution("weather-saved-credit", PaneRegion.Primary, geography: true);
        }

        yield return PaneControl.For<WeatherUnitPicker, WeatherUnitControl>("weather-units", PaneRegion.Side,
            new(_unit, _unitSaving || _places is null, Handle<TemperatureUnit>(SetUnitAsync)));
        yield return PaneControl.For<WeatherPlaceSearch, WeatherSearchControl>("weather-search", PaneRegion.Side,
            new(_query, _searching, Handle<string>(query => { _query = query; return Task.CompletedTask; }), Handle(SearchAsync)));
        if (_searchFailed)
            yield return new PaneStateControl("weather-search-error", PaneRegion.Side, PaneStateKind.Error,
                "Place search is temporarily unavailable. Try again shortly.");
        else if (_searching)
            yield return new PaneStateControl("weather-searching", PaneRegion.Side, PaneStateKind.Loading, "Searching places…");
        else if (_results is { Count: 0 })
            yield return new PaneStateControl("weather-no-results", PaneRegion.Side, PaneStateKind.Notice, "No places found. Try a different city or postal code.");
        else if (_results is { Count: > 0 } results)
        {
            yield return new PaneListControl("weather-search-results", PaneRegion.Side, "Choose a search result", "weather-results-title",
                results.Select(location =>
                {
                    var saved = _places?.Any(place => place.Location.Id == location.Id) == true;
                    return new PaneListRow(location.Id, PlaceName(location), Actions:
                        [new(saved ? "Saved" : "Save place", Bind(location, SaveAsync))
                        {
                            AccessibleLabel = saved ? $"{PlaceName(location)} is saved" : $"Save {PlaceName(location)}",
                            Disabled = _writing || saved || _places is null,
                        }]);
                }).ToArray());
            yield return Attribution("weather-search-credit", PaneRegion.Side, geography: true);
        }

        if (_places is { Count: > 0 } available && !available.Any(place => place.IsDefault))
            yield return new PaneStateControl("weather-choose-default", PaneRegion.Main, PaneStateKind.Notice,
                "No default place is set. Choose a saved place and select Set as default.");

        if (Selected is not { } selected)
            yield break;

        var current = _report?.Current;
        var forecast = _report?.Forecast;
        if (_weatherRequest is not null)
            yield return new PaneStateControl("weather-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading weather…");
        else if (current is null)
            yield return new PaneStateControl("weather-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "Current conditions are unavailable for this place.");
        else if (_weatherFailed)
            yield return new PaneStateControl("weather-refresh-failed", PaneRegion.Main, PaneStateKind.Notice,
                "Couldn't refresh. Showing the last available estimates.");

        yield return PaneControl.For<WeatherConditions, WeatherConditionsControl>("weather-conditions", PaneRegion.Main,
            new(selected.Label ?? PlaceName(selected.Location), current,
                current is not null && Clock.GetUtcNow() - current.ModelTime >= StaleAfter,
                _weatherRequest is not null, Bind(selected, ReadWeatherAsync))
            {
                Unit = _unit, TimeZone = forecast?.TimeZone, Credit = _report?.Credit,
            });
        foreach (var control in AlertControls(selected, forecast?.TimeZone))
            yield return control;
        foreach (var control in RadarControls(selected, forecast?.TimeZone))
            yield return control;
        if (forecast is not null && _report is { } report)
            yield return PaneControl.For<WeatherForecastView, WeatherForecastControl>("weather-forecast", PaneRegion.Main,
                new(forecast, report.RetrievedAt, Clock.GetUtcNow() - report.RetrievedAt >= StaleAfter, _unit) { Credit = report.Credit });
        else if (_report is not null && _weatherRequest is null)
            yield return new PaneStateControl("weather-forecast-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "The forecast is unavailable for this place.");
        yield return PaneControl.For<WeatherPlaceEditor, WeatherEditorControl>("weather-edit-place", PaneRegion.Main,
            new(selected.Location.Id, selected.Label ?? PlaceName(selected.Location), _label, _writing || _loadFailed, selected.IsDefault,
                Handle<string>(label => { _label = label; return Task.CompletedTask; }),
                Bind(selected.Location.Id, RenameAsync),
                Bind(selected.Location.Id, id => UpdateAsync(() => Inputs.SetDefaultAsync(id, Lifetime), "Default place updated.")),
                Bind(selected, RemoveAsync)));
    }

    private IEnumerable<PaneControl> AlertControls(SavedWeatherPlace selected, TimeZoneInfo? zone)
    {
        var now = Clock.GetUtcNow();
        var active = _alerts?.Alerts.Where(alert => alert.IsActive(now)).ToArray() ?? [];
        // After a failed refresh, an empty list would read as an all-clear, so show the feed as unavailable instead.
        if (_alerts is null || _alertsFailed && _alerts.Coverage == AlertCoverage.Covered && active.Length == 0)
        {
            if (_alertsRequest is not null)
                yield return new PaneStateControl("weather-alerts-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading weather alerts…");
            else if (_alertsFailed)
                yield return new PaneStateControl("weather-alerts-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                    "Weather alerts are temporarily unavailable. Try again shortly.",
                    new("Try again", Bind(selected, ReadAlertsAsync)) { AccessibleLabel = "Try loading weather alerts again" });
            yield break;
        }

        if (_alertsFailed)
            yield return new PaneStateControl("weather-alerts-refresh-failed", PaneRegion.Main, PaneStateKind.Notice,
                "Couldn't refresh weather alerts. Showing alerts from the last check that haven't expired.");
        if (_alerts.Coverage == AlertCoverage.NotCovered)
        {
            yield return new PaneStateControl("weather-alerts-no-coverage", PaneRegion.Main, PaneStateKind.Notice,
                "Official weather alerts aren't available for this place. NWS alerts cover only the United States and its territories.");
            yield break;
        }

        yield return PaneControl.For<WeatherAlertsView, WeatherAlertsControl>("weather-alerts", PaneRegion.Main,
            new(selected.Label ?? PlaceName(selected.Location), active,
                _alerts.RetrievedAt, _alertsRequest is not null, Bind(selected, ReadAlertsAsync)) { TimeZone = zone });
    }

    private IEnumerable<PaneControl> RadarControls(SavedWeatherPlace selected, TimeZoneInfo? zone)
    {
        var retry = new PaneButton("Try again", Bind(selected, ReadRadarAsync));
        if (_radar is null)
        {
            if (_radarRequest is not null)
                yield return new PaneStateControl("weather-radar-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading radar…");
            else if (_radarFailed)
                yield return new PaneStateControl("weather-radar-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                    "Radar is temporarily unavailable. Try again shortly.", retry);
            yield break;
        }

        if (_radarFailed)
            yield return new PaneStateControl("weather-radar-refresh-failed", PaneRegion.Main, PaneStateKind.Notice,
                "Couldn't refresh radar. Showing the last available frames.");
        if (_radar.Coverage == RadarCoverage.NotCovered)
        {
            yield return new PaneStateControl("weather-radar-no-coverage", PaneRegion.Main, PaneStateKind.Notice,
                "Radar isn't available for this place. NOAA/NWS radar covers only the United States and its territories.");
            yield break;
        }

        var latest = _radar.Frames.Count > 0 ? _radar.Frames[^1].CapturedAt : (DateTimeOffset?)null;
        yield return PaneControl.For<WeatherRadarView, WeatherRadarControl>("weather-radar", PaneRegion.Main,
            new(selected.Label ?? PlaceName(selected.Location), _radar, _radarFrame, _playback is not null,
                _radarRequest is not null, Handle(TogglePlaybackAsync), Handle<int>(SelectFrameAsync), Bind(selected, ReadRadarAsync))
            {
                TimeZone = zone,
                IsStale = latest is { } time && Clock.GetUtcNow() - time >= RadarDelayedAfter,
            });
    }

    private static PaneControl Attribution(string id, PaneRegion region, bool geography) =>
        PaneControl.For<WeatherAttribution, bool>(id, region, geography);

    private static string PlaceName(WeatherLocation location) => string.Join(", ",
        new[] { location.City, location.Region, location.Country }
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase));

    private async Task LoadSavedAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var places = await Inputs.ListAsync(Lifetime);
            var unit = await Inputs.ReadUnitAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;

            _unit = unit;

            var previous = Selected;
            _places = places;
            _loadFailed = false;
            var next = places.FirstOrDefault(place => place.Location.Id == _preferredId) ?? Selected
                ?? places.FirstOrDefault(place => place.IsDefault);
            _preferredId = null;
            if (_selectedId != next?.Location.Id)
            {
                if (next is not null)
                    await SelectAsync(next);
                else
                    ClearSelection();
            }
            else if (_label == (previous?.Label ?? ""))
                _label = next?.Label ?? "";
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load saved weather places ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }

    private void ClearSelection()
    {
        _weatherRequest?.Cancel();
        _weatherRequest = null;
        _report = null;
        _weatherFailed = false;
        _radarRequest?.Cancel();
        _radarRequest = null;
        StopPlayback();
        _radar = null;
        _radarFailed = false;
        _radarFrame = 0;
        _alertsRequest?.Cancel();
        _alertsRequest = null;
        _alerts = null;
        _alertsFailed = false;
        _selectedId = null;
        _label = "";
    }

    private Task SelectAsync(SavedWeatherPlace place)
    {
        ClearSelection();
        _selectedId = place.Location.Id;
        _label = place.Label ?? "";
        // Radar and alerts are independent: each renders when it arrives and never delays current weather or the forecast.
        _ = ReadInBackgroundAsync(() => ReadAlertsAsync(place));
        _ = ReadInBackgroundAsync(() => ReadRadarAsync(place));
        return ReadWeatherAsync(place);
    }

    private async Task ReadInBackgroundAsync(Func<Task> read)
    {
        await read();
        if (!Lifetime.IsCancellationRequested) StateHasChanged();
    }

    private async Task ReadAlertsAsync(SavedWeatherPlace place)
    {
        if (place.Location.Id != _selectedId) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _alertsRequest?.Cancel();
        _alertsRequest = request;
        _alertsFailed = false;
        StateHasChanged();
        try
        {
            var report = await Inputs.ReadAlertsAsync(place.Location, request.Token);
            if (!request.IsCancellationRequested) _alerts = report;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ex is not AlertsUnavailableException)
                Logger.LogWarning("Cannot read weather alerts ({FailureType}).", ex.GetType().Name);
            if (!request.IsCancellationRequested) _alertsFailed = true;
        }
        finally
        {
            if (ReferenceEquals(_alertsRequest, request)) _alertsRequest = null;
        }
    }

    private async Task ReadRadarAsync(SavedWeatherPlace place)
    {
        if (place.Location.Id != _selectedId) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _radarRequest?.Cancel();
        _radarRequest = request;
        _radarFailed = false;
        StateHasChanged();
        try
        {
            var report = await Inputs.ReadRadarAsync(place.Location, request.Token);
            if (!request.IsCancellationRequested)
            {
                StopPlayback();
                // A successful refresh starts a new image load attempt even when the URLs are unchanged.
                _radar = report with { };
                _radarFrame = Math.Max(0, report.Frames.Count - 1);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ex is not RadarUnavailableException)
                Logger.LogWarning("Cannot read radar ({FailureType}).", ex.GetType().Name);
            if (!request.IsCancellationRequested) _radarFailed = true;
        }
        finally
        {
            if (ReferenceEquals(_radarRequest, request)) _radarRequest = null;
        }
    }

    private Task TogglePlaybackAsync()
    {
        if (_playback is not null)
            StopPlayback();
        else if (_radar is { Frames.Count: > 1 })
        {
            _playback = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
            _ = PlayAsync(_playback.Token);
        }
        return Task.CompletedTask;
    }

    private Task SelectFrameAsync(int frame)
    {
        StopPlayback();
        if (_radar is { } radar && frame >= 0 && frame < radar.Frames.Count) _radarFrame = frame;
        return Task.CompletedTask;
    }

    private void StopPlayback()
    {
        _playback?.Cancel();
        _playback = null;
    }

    private async Task PlayAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(FrameInterval, Clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                await InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || _radar is not { Frames.Count: > 1 } radar) return;
                    _radarFrame = (_radarFrame + 1) % radar.Frames.Count;
                    StateHasChanged();
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task ReadWeatherAsync(SavedWeatherPlace place)
    {
        if (place.Location.Id != _selectedId) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _weatherRequest?.Cancel();
        _weatherRequest = request;
        _weatherFailed = false;
        StateHasChanged();
        try
        {
            var report = await Inputs.ReadWeatherAsync(place.Location, request.Token);
            if (!request.IsCancellationRequested) _report = report;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (WeatherUnavailableException)
        {
            if (!request.IsCancellationRequested) _weatherFailed = true;
        }
        finally
        {
            if (ReferenceEquals(_weatherRequest, request)) _weatherRequest = null;
        }
    }

    private async Task SearchAsync()
    {
        if (_searching) return;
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

    private Task SaveAsync(WeatherLocation location) => WriteAsync(async () =>
    {
        switch (await Inputs.SaveAsync(location, Lifetime))
        {
            case SaveWeatherPlaceResult.Saved:
                _preferredId = location.Id;
                _notice = "Place saved.";
                break;
            case SaveWeatherPlaceResult.AlreadySaved:
                _notice = "That place is already saved.";
                break;
            case SaveWeatherPlaceResult.LimitReached:
                _writeError = "Your saved places are full. Remove one before adding another.";
                break;
        }
    });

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

    private Task RemoveAsync(SavedWeatherPlace place) =>
        UpdateAsync(() => Inputs.RemoveAsync(place.Location.Id, Lifetime), !place.IsDefault ? "Place removed."
            : _places?.Count == 1 ? "Default place removed. Save another place to set a new default."
            : "Default place removed.");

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
