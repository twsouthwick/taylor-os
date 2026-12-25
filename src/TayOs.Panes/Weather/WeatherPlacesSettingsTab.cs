using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using static TayOs.Components.Panes.Weather.WeatherFormat;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPlacesSettingsTab : ControlPane
{
    private IWeatherSettingsInputs Inputs => RequireUserFeature<IWeatherSettingsInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<WeatherPlacesSettingsTab> Logger { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;

    private IReadOnlyList<SavedWeatherPlace>? _places;
    private IReadOnlyList<WeatherLocation>? _results;
    private WeatherLocation? _added;
    private long? _selectedId;
    private int _loadVersion;
    private TemperatureUnit _unit;
    private bool _loadFailed, _writing, _searching, _searchFailed, _unitSaving;
    private string _query = "", _label = "";
    private string? _writeError, _notice;

    private SavedWeatherPlace? Selected => _places?.FirstOrDefault(place => place.Location.Id == _selectedId);

    protected override Task OnInitializedAsync()
    {
        Watch([WeatherPaneView.SavedPlacesChanged, WeatherPaneView.PreferencesChanged], LoadSavedAsync);
        return LoadSavedAsync();
    }

    protected override void OnParametersSet()
    {
        var item = Navigation?.Current.ItemId;
        long? selection = item is not null && WeatherPaneView.TryParsePlaceId(item, out var id) ? id : null;
        if (_selectedId == selection) return;
        _selectedId = selection;
        _label = Selected?.Label ?? "";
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
        if (_added is { } added)
        {
            yield return new PaneStateControl("weather-place-saved", PaneRegion.Top, PaneStateKind.Notice,
                $"Saved {PlaceName(added)}. Open Weather to load the forecast.");
            yield return new PaneButtonControl("weather-read", PaneRegion.Top,
                Link($"Open weather for {PlaceName(added)}", WeatherPaneView.Place(added.Id)));
        }

        if (_places is null && !_loadFailed)
            yield return new PaneStateControl("weather-saved-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading saved places…");
        else if (_places is { Count: 0 })
            yield return new PaneStateControl("weather-saved-empty", PaneRegion.Main, PaneStateKind.Empty,
                "No saved places yet. Search for a city or postal code to add one.");
        else if (_places is { Count: > 0 } places)
            yield return new PaneListControl("weather-saved-places", PaneRegion.Main, "Saved places", "weather-saved-title",
                [.. places.Select(place => new PaneListRow(place.Location.Id, place.Label ?? PlaceName(place.Location),
                    place.Label is null ? null : PlaceName(place.Location), place.IsDefault ? "Default" : null,
                    Actions: [Link("Manage", WeatherPlacesSection.Destination(place.Location.Id)) with
                    {
                        AccessibleLabel = $"Manage {place.Label ?? PlaceName(place.Location)}",
                    }]))]);

        if (Selected is { } selected)
        {
            var id = selected.Location.Id;
            yield return PaneControl.For<WeatherPlaceEditor, WeatherEditorControl>("weather-edit-place", PaneRegion.Main,
                new(id, selected.Label ?? PlaceName(selected.Location), _label, _writing || _loadFailed, selected.IsDefault,
                    Handle<string>(label => { _label = label; return Task.CompletedTask; }),
                    Bind(id, RenameAsync),
                    Bind(id, place => UpdateAsync(() => Inputs.SetDefaultAsync(place, Lifetime), "Default place updated.")),
                    Bind(selected, RemoveAsync)));
        }
        else if (_selectedId is not null && _places is not null && !_loadFailed)
            yield return new PaneStateControl("weather-place-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "This place isn't available. It may have been removed.", Link("Back to Weather places", WeatherPlacesSection.Destination()));

        yield return PaneControl.For<WeatherUnitPicker, WeatherUnitControl>("weather-units", PaneRegion.Main,
            new(_unit, _unitSaving || _places is null || _loadFailed, Handle<TemperatureUnit>(SetUnitAsync)));
        foreach (var control in SearchControls())
            yield return control;
    }

    private PaneButton Link(string label, PaneDestination destination) =>
        new(label, default) { Href = Routes.Href(destination), SameTab = true };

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
        {
            yield return new PaneListControl("weather-search-results", PaneRegion.Main, "Choose a search result", "weather-results-title",
                [.. results.Select(location =>
                {
                    var saved = _places?.Any(place => place.Location.Id == location.Id) == true;
                    return new PaneListRow(location.Id, PlaceName(location), Actions:
                        [new(saved ? "Saved" : "Save place", Bind(location, SaveAsync))
                        {
                            AccessibleLabel = saved ? $"{PlaceName(location)} is saved" : $"Save {PlaceName(location)}",
                            Disabled = _writing || saved || _places is null || _loadFailed,
                        }]);
                })]);
            yield return PaneControl.For<WeatherCredits, WeatherCreditsControl>("weather-credits", PaneRegion.Main,
                new([], false, false, true));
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

            var previousLabel = Selected?.Label ?? "";
            _places = places;
            if (_label == previousLabel)
                _label = Selected?.Label ?? "";
            if (!_unitSaving)
                _unit = unit;
            _loadFailed = false;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load saved weather places ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }

    private async Task SearchAsync()
    {
        if (_searching || _writing) return;
        _added = null;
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

    private Task SaveAsync(WeatherLocation location) => WriteAsync(async () =>
    {
        switch (await Inputs.SaveAsync(location, Lifetime))
        {
            case SaveWeatherPlaceResult.Saved:
                _added = location;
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
        return UpdateAsync(async () =>
        {
            if (!await Inputs.RenameAsync(id, label, Lifetime)) return false;
            if (_selectedId == id) _label = label;
            return true;
        }, "Place name updated.");
    }

    private async Task RemoveAsync(SavedWeatherPlace place)
    {
        var origin = Navigation?.Current;
        var removed = false;
        await UpdateAsync(async () => removed = await Inputs.RemoveAsync(place.Location.Id, Lifetime),
            !place.IsDefault ? "Place removed."
                : _places?.Count == 1 ? "Default place removed. Save another place to set a new default."
                : "Default place removed.");
        if (removed && !Lifetime.IsCancellationRequested && Navigation is { Navigate.HasDelegate: true } navigation
            && navigation.Current == origin)
            await navigation.Navigate.InvokeAsync(WeatherPlacesSection.Destination());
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
        if (_writing || _loadFailed) return;
        _writing = true;
        _added = null;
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
}
