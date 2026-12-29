using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;
using static TayOs.Components.Panes.Weather.WeatherFormat;

namespace TayOs.Components.Panes.Weather;

public sealed class WeatherPlacesSettingsTab : ControlPane
{
    private IWeatherSettingsInputs Inputs => RequireUserFeature<IWeatherSettingsInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<WeatherPlacesSettingsTab> Logger { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;

    private IReadOnlyList<SavedWeatherPlace>? _places;
    private IReadOnlyList<WeatherLocation>? _results;
    private (WeatherLocation Location, bool IsDefault, bool RefreshFailed)? _added;
    private IntegrationProviderChoice[]? _searchProviders;
    private IntegrationProviderChoice[] _companions = [];
    private long? _selectedResult;
    private long? _selectedId;
    private int _loadVersion, _providerVersion, _focusVersion;
    // Null until the owner picks units; the picker then shows the browser locale's default, which isn't saved.
    private TemperatureUnit? _unitChoice, _localeUnit;
    private bool _loadFailed, _providersFailed, _writing, _searching, _searchFailed, _unitSaving;
    private string _query = "", _label = "";
    private string? _writeError, _notice;

    private SavedWeatherPlace? Selected => _places?.FirstOrDefault(place => place.Location.Id == _selectedId);

    protected override async Task OnInitializedAsync()
    {
        Watch([WeatherPaneView.SavedPlacesChanged, WeatherPaneView.PreferencesChanged], LoadSavedAsync);
        Watch(IUserProviders.Changed, LoadProvidersAsync);
        await LoadProvidersAsync();
        await LoadSavedAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        var unit = await WeatherUnits.ReadLocaleDefaultAsync(Js, Logger, Lifetime);
        if (Lifetime.IsCancellationRequested || unit == _localeUnit) return;
        _localeUnit = unit;
        StateHasChanged();
    }

    protected override void OnParametersSet()
    {
        var item = ConnectionDetailSelection is { } detail ? detail.ItemId : Navigation?.Current.ItemId;
        long? selection = item is not null && WeatherPaneView.TryParsePlaceId(item, out var id) ? id : null;
        if (_selectedId == selection) return;
        _selectedId = selection;
        _label = Selected?.Label ?? "";
    }

    protected override IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection)
    {
        foreach (var control in DescribeControls())
        {
            if (control.Id is "weather-saved-unavailable" or "weather-saved-loading" or "weather-write-error" or "weather-write-notice"
                || selection.Kind switch
                {
                    ConnectionDetailKind.Row => control.Id is "weather-edit-place" or "weather-place-unavailable",
                    ConnectionDetailKind.Group => control.Id is "weather-units" or "weather-companions" or "weather-search-options-unavailable",
                    ConnectionDetailKind.Add => control.Id is not ("weather-saved-places" or "weather-units" or "weather-companions"),
                    _ => false,
                })
                yield return control;
        }
        if (selection.Kind == ConnectionDetailKind.Row && Selected is { } place)
            yield return new PaneListControl("weather-place-actions", PaneRegion.Detail, "Forecast settings", "weather-place-actions-title",
                [SavedRow(place, manage: false)]);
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
        if (_providersFailed)
            yield return new PaneStateControl("weather-search-options-unavailable", PaneRegion.Top, PaneStateKind.Error,
                "Couldn't load place search settings.", new("Try again", Handle(LoadProvidersAsync)));
        if (_searchProviders is { Length: 0 })
            yield return new PaneStateControl("weather-search-unregistered", PaneRegion.Top, PaneStateKind.Notice,
                "Place search isn't available on this server.");
        if (_searchFailed)
            yield return new PaneStateControl("weather-search-error", PaneRegion.Top, PaneStateKind.Error,
                "Place search is temporarily unavailable. Try again shortly.");
        if (_added is { } added)
        {
            yield return new PaneStateControl("weather-place-saved", PaneRegion.Top, PaneStateKind.Notice,
                $"Saved {added.Location.City}." + (added.IsDefault ? " It's your default place." : "")
                + (added.RefreshFailed ? " Use Refresh in Weather to load the forecast." : ""));
            yield return new PaneButtonControl("weather-read", PaneRegion.Top,
                Link("Open Weather", WeatherPaneView.Place(added.Location.Id)));
            yield return new PaneButtonControl("weather-add-another", PaneRegion.Top,
                new("Add another place", Handle(AddAnotherAsync)));
        }

        if (_places is null && !_loadFailed)
            yield return new PaneStateControl("weather-saved-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading saved places…");
        else if (_places is { Count: > 0 } places)
            yield return new PaneListControl("weather-saved-places", PaneRegion.Main, "Saved places", "weather-saved-title",
                [.. places.Select(place => SavedRow(place))]);

        if (Selected is { } selected)
        {
            var id = selected.Location.Id;
            yield return PaneControl.For<WeatherPlaceEditor, WeatherEditorControl>("weather-edit-place", PaneRegion.Main,
                new(id, selected.Label ?? PlaceName(selected.Location), _label, _writing || _loadFailed,
                    Handle<string>(label => { _label = label; return Task.CompletedTask; }),
                    Bind(id, RenameAsync),
                    Bind(selected, RemoveAsync)));
        }
        else if (_selectedId is not null && _places is not null && !_loadFailed)
            yield return new PaneStateControl("weather-place-unavailable", PaneRegion.Top, PaneStateKind.Notice,
                "This place isn't available. It may have been removed.", Link("Back to Weather places", WeatherPlacesSection.Destination()));

        foreach (var control in SearchControls())
            yield return control;
        if (!_providersFailed && _companions.Length > 0)
            yield return new PaneListControl("weather-companions", PaneRegion.Main, "Optional services for saved places",
                "weather-companions-title", [.. _companions.Select(CompanionRow)]);
        yield return PaneControl.For<WeatherUnitPicker, WeatherUnitControl>("weather-units", PaneRegion.Main,
            new(WeatherUnits.Effective(_unitChoice, _localeUnit), _unitSaving || _places is null || _loadFailed,
                Handle<TemperatureUnit>(SetUnitAsync))
            {
                IsDefault = _unitChoice is null,
            });
    }

    private PaneListRow SavedRow(SavedWeatherPlace place, bool manage = true)
    {
        var id = place.Location.Id;
        var name = place.Label ?? PlaceName(place.Location);
        List<PaneButton> actions = [];
        if (!place.IsDefault)
            actions.Add(new("Set as default", Bind(id, SetDefaultAsync))
            {
                AccessibleLabel = $"Set {name} as default",
                Disabled = _writing || _loadFailed,
            });
        if (place.ResumeRequired)
            actions.Add(new("Resume", Bind(id, ResumeAsync))
            {
                AccessibleLabel = $"Resume {name}",
                Disabled = _writing || _loadFailed,
            });
        if (manage)
            actions.Add(Link("Manage", WeatherPlacesSection.Destination(id)) with { AccessibleLabel = $"Manage {name}" });
        return new(id, name, place.Label is null ? null : PlaceName(place.Location),
            Status: place.ResumeRequired ? new("Forecast paused", StatusTone.Warning)
                : place.IsDefault ? new("Default", StatusTone.Neutral) : null, Actions: actions);
    }

    private PaneListRow CompanionRow(IntegrationProviderChoice choice) =>
        new(choice.Provider.Id, choice.Provider.DisplayName, choice.Provider.Description,
            Status: choice.Enabled ? new("Added", StatusTone.Neutral) : null,
            Actions: [new(choice.Enabled ? "Remove" : "Add", Bind(choice, SaveCompanionAsync))
            {
                AccessibleLabel = $"{(choice.Enabled ? "Remove" : "Add")} {choice.Provider.DisplayName} for weather places",
                Disabled = _writing,
            }]);

    private PaneButton Link(string label, PaneDestination destination) =>
        new(label, default) { Href = Routes.Href(destination), SameTab = true };

    private IEnumerable<PaneControl> SearchControls()
    {
        if (_searchProviders is not { Length: > 0 } || _providersFailed) yield break;
        yield return PaneControl.For<WeatherPlaceSearch, WeatherSearchControl>("weather-search", PaneRegion.Main,
            new(_query, _searching, _focusVersion, Handle<string>(query => { _query = query; return Task.CompletedTask; }), Handle(SearchAsync)));
        if (_searching)
            yield return new PaneStateControl("weather-searching", PaneRegion.Main, PaneStateKind.Loading, "Searching places…");
        else if (_results is { Count: 0 })
            yield return new PaneStateControl("weather-no-results", PaneRegion.Top, PaneStateKind.Notice,
                "No places found. Try a different city or postal code.");
        else if (_results is { Count: > 0 } results)
        {
            var duplicates = results.GroupBy(location => (location.City, Detail: ResultDetail(location)))
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
            var saved = _places?.Select(place => place.Location.Id).ToHashSet() ?? [];
            var rows = results.Select(location =>
            {
                var detail = ResultDetail(location);
                if (duplicates.Contains((location.City, detail)))
                {
                    var coordinates = FormattableString.Invariant($"{location.Latitude:F2}, {location.Longitude:F2}");
                    detail = detail.Length == 0 ? coordinates : $"{detail} ({coordinates})";
                }
                return new WeatherSearchResult(location.Id, location.City, detail, saved.Contains(location.Id));
            }).ToArray();
            var selected = results.FirstOrDefault(location => location.Id == _selectedResult && !saved.Contains(location.Id));
            yield return PaneControl.For<WeatherSearchResults, WeatherSearchResultsControl>("weather-search-results", PaneRegion.Main,
                new(rows, _selectedResult, _writing, Handle<long>(id =>
                {
                    _selectedResult = id;
                    return Task.CompletedTask;
                }), selected is null ? null : new($"Save {selected.City}", Bind(selected, SaveAsync))
                {
                    Kind = PaneActionKind.Primary, Disabled = _writing || _places is null || _loadFailed,
                }));
            yield return PaneControl.For<WeatherCredits, WeatherCreditsControl>("weather-credits", PaneRegion.Main,
                new([], false, false, true));
        }
    }

    private static string ResultDetail(WeatherLocation location) =>
        string.Join(", ", new[] { location.Region, location.Country }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private async Task LoadProvidersAsync()
    {
        var version = ++_providerVersion;
        if (User is not { } user) return;
        try
        {
            var choices = await user.Providers.ListAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _providerVersion) return;
            _searchProviders = [.. WeatherPlacesSection.SearchProviders(choices)];
            _companions = [.. choices.Where(choice => WeatherPlacesSection.IsWeatherCompanion(choice.Provider))];
            _providersFailed = false;
            if (!_searchProviders.Any(choice => choice.Enabled))
            {
                _results = null;
                _selectedResult = null;
                _searchFailed = false;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load weather search provider choices ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _providerVersion) _providersFailed = true;
        }
    }

    private Task SaveCompanionAsync(IntegrationProviderChoice choice) => WriteAsync(async () =>
    {
        if (User is not { } user) return;
        await user.Providers.SetEnabledAsync(choice.Provider.Id, !choice.Enabled, Lifetime);
        await LoadProvidersAsync();
    });

    private Task AddAnotherAsync()
    {
        _added = null;
        _query = "";
        _results = null;
        _selectedResult = null;
        _focusVersion++;
        return Task.CompletedTask;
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
                _unitChoice = unit;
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
        _selectedResult = null;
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
            if (!Lifetime.IsCancellationRequested && _searchProviders is { Length: > 0 })
                _results = results;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (ProviderDisabledException)
        {
            await LoadProvidersAsync();
        }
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
        var result = await Inputs.SaveAsync(location, Lifetime);
        switch (result)
        {
            case SaveWeatherPlaceResult.Saved:
            case SaveWeatherPlaceResult.SavedAsDefault:
                _selectedResult = null;
                _added = (location, result == SaveWeatherPlaceResult.SavedAsDefault, false);
                try
                {
                    // The durable queue checks for active refreshes under the owner lock; the displayed jobs can lag.
                    await WeatherPaneView.QueueRefreshAsync(RequireUserFeature<IAgentOrchestratorService>(), Lifetime);
                }
                catch (Exception ex) when (ex is InvalidOperationException || IsStoreFailure(ex))
                {
                    Logger.LogWarning("Cannot queue a refresh after saving a weather place ({FailureType}).", ex.GetType().Name);
                    if (!Lifetime.IsCancellationRequested) _added = (location, result == SaveWeatherPlaceResult.SavedAsDefault, true);
                }
                await FinishConnectionAddAsync(WeatherPlacesSection.SectionId, WeatherPaneView.FormatPlaceId(location.Id),
                    _added is { RefreshFailed: true } ? $"Saved {location.City}. The forecast refresh couldn't be queued."
                    : result == SaveWeatherPlaceResult.SavedAsDefault ? $"Saved {location.City} as your default place."
                    : $"Saved {location.City}.");
                break;
            case SaveWeatherPlaceResult.AlreadySaved:
                _notice = "That place is already saved.";
                break;
            case SaveWeatherPlaceResult.LimitReached:
                _writeError = "Your saved places are full. Remove one before adding another.";
                break;
        }
    });

    private Task SetDefaultAsync(long id) =>
        UpdateAsync(() => Inputs.SetDefaultAsync(id, Lifetime), "Default place updated.");

    private Task ResumeAsync(long id) =>
        UpdateAsync(() => Inputs.ResumeAsync(id, Lifetime), "Forecast resumed.");

    private async Task SetUnitAsync(TemperatureUnit unit)
    {
        if (_unitSaving || unit == _unitChoice) return;
        var previous = _unitChoice;
        _unitChoice = unit;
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
                _unitChoice = previous;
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
            await navigation.Navigate.InvokeAsync(ConnectionRoutes.List);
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
