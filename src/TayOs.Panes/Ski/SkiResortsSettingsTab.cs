using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Mountains;
using TayOs.Services;

namespace TayOs.Components.Panes.Ski;

public sealed record SkiSearchControl(string Query, bool Busy, string ProviderName, EventCallback<string> QueryChanged,
    EventCallback Submit);

/// <summary>
/// The name form for adding or renaming a resort. <paramref name="LinkChanged"/> is set only when adding, which also asks
/// for the optional conditions link. <paramref name="Place"/> describes the chosen search result.
/// </summary>
public sealed record SkiResortFormControl(string Id, string Title, string? Place, string Name, string Link, string? Error, bool Busy,
    string SaveLabel, EventCallback<string> NameChanged, EventCallback<string>? LinkChanged, EventCallback Save, EventCallback Cancel);

/// <summary>Adds ski resorts through place search and lists, renames and removes the owner's saved resorts.</summary>
public sealed class SkiResortsSettingsTab : ControlPane
{
    private ISkiSettingsInputs Inputs => RequireUserFeature<ISkiSettingsInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<SkiResortsSettingsTab> Logger { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;

    private IReadOnlyList<SavedSkiResort>? _resorts;
    private SkiPlaceSearchStatus? _search;
    private IReadOnlyList<SkiPlaceResult>? _results;
    private SkiPlaceResult? _chosen;
    private SavedSkiResort? _renaming;
    private int _loadVersion;
    private bool _loadFailed, _searching, _searchFailed, _writing;
    private string _query = "", _name = "", _link = "";
    private string? _formError, _writeError, _notice;

    private bool AtLimit => _resorts?.Count >= ISkiResorts.MaxResorts;

    protected override Task OnInitializedAsync()
    {
        Watch([ISkiResorts.Changed, IUserProviders.Changed], LoadAsync);
        return LoadAsync();
    }

    internal static string Subtitle(SavedSkiResort resort) => resort.Link?.Host ?? "Saved resort";

    protected override IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection)
    {
        if (selection.Kind == ConnectionDetailKind.Add)
        {
            foreach (var control in DescribeControls().Where(control => control.Id is not ("ski-saved-empty" or "ski-saved-resorts" or "ski-rename")))
                yield return control;
            yield break;
        }
        if (selection.Kind != ConnectionDetailKind.Row)
            yield break;

        foreach (var control in DescribeControls().Where(control => control.Id is "ski-write-error" or "ski-write-notice"
            or "ski-saved-unavailable" or "ski-saved-loading"))
            yield return control;
        if (_loadFailed || _resorts is not { } resorts || _search is null)
            yield break;
        if (resorts.FirstOrDefault(resort => resort.Id.ToString(CultureInfo.InvariantCulture) == selection.ItemId) is not { } selected)
        {
            yield return new PaneStateControl("ski-resort-missing", PaneRegion.Detail, PaneStateKind.Notice, "This resort is no longer saved.");
            yield break;
        }
        yield return new PaneListControl("ski-resort", PaneRegion.Detail, "Saved resort", "ski-resort-title", [ResortRow(selected)]);
        if (_renaming?.Id == selected.Id)
            foreach (var control in DescribeControls().Where(control => control.Id == "ski-rename"))
                yield return control;
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("ski-help", PaneRegion.Intro,
            $"Save up to {ISkiResorts.MaxResorts} ski resorts. Search for a town or mountain near each resort, then name it.");
        if (_writeError is { } error)
            yield return new PaneStateControl("ski-write-error", PaneRegion.Top, PaneStateKind.Error, error);
        if (_notice is { } notice)
            yield return new PaneStateControl("ski-write-notice", PaneRegion.Top, PaneStateKind.Notice, notice);

        if (_loadFailed)
        {
            yield return new PaneStateControl("ski-saved-unavailable", PaneRegion.Main, PaneStateKind.Error,
                "Saved ski resorts are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_resorts is not { } resorts || _search is not { } search)
        {
            yield return new PaneStateControl("ski-saved-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading saved ski resorts…");
            yield break;
        }

        if (resorts.Count == 0)
            yield return new PaneStateControl("ski-saved-empty", PaneRegion.Main, PaneStateKind.Empty, "No saved ski resorts yet.");
        else
            yield return new PaneListControl("ski-saved-resorts", PaneRegion.Main,
                $"Saved resorts ({resorts.Count} of {ISkiResorts.MaxResorts})", "ski-saved-title",
                [.. resorts.Select(ResortRow)]);

        if (_renaming is { } renaming)
            yield return PaneControl.For<SkiResortForm, SkiResortFormControl>("ski-rename", PaneRegion.Main,
                new("ski-rename", $"Rename {renaming.Name}", null, _name, "", _formError, _writing, "Save name",
                    Handle<string>(SetNameAsync), null, Bind(renaming, RenameAsync), Handle(CancelFormAsync)));

        if (search.ProviderName is null)
        {
            yield return new PaneStateControl("ski-search-unregistered", PaneRegion.Main, PaneStateKind.Notice,
                "Place search isn't available on this server, so you can't add ski resorts. You can still rename and remove saved ones.");
            yield break;
        }
        if (!search.Enabled)
        {
            yield return new PaneStateControl("ski-search-off", PaneRegion.Main, PaneStateKind.Notice,
                $"Turn on {search.ProviderName} in Settings to search for places and add ski resorts.",
                new("Open providers", default)
                    { Href = Routes.Href(SettingsPaneView.Destination(SettingsPaneView.ProvidersSection)), SameTab = true });
            yield break;
        }
        if (AtLimit)
        {
            yield return new PaneStateControl("ski-limit", PaneRegion.Main, PaneStateKind.Notice,
                $"You've saved {ISkiResorts.MaxResorts} ski resorts, the most you can keep. Remove one to add another.");
            yield break;
        }

        if (_chosen is { } chosen)
        {
            yield return PaneControl.For<SkiResortForm, SkiResortFormControl>("ski-add", PaneRegion.Main,
                new("ski-add", "Name the resort", Describe(chosen), _name, _link, _formError, _writing, "Save resort",
                    Handle<string>(SetNameAsync), Handle<string>(link => { _link = link; return Task.CompletedTask; }),
                    Bind(chosen, AddAsync), Handle(CancelFormAsync)));
            yield break;
        }

        yield return PaneControl.For<SkiResortSearch, SkiSearchControl>("ski-search", PaneRegion.Main,
            new(_query, _searching, search.ProviderName, Handle<string>(query => { _query = query; return Task.CompletedTask; }),
                Handle(SearchAsync)));
        if (_searchFailed)
            yield return new PaneStateControl("ski-search-error", PaneRegion.Main, PaneStateKind.Error,
                "Place search is temporarily unavailable. Try again shortly.");
        else if (_searching)
            yield return new PaneStateControl("ski-searching", PaneRegion.Main, PaneStateKind.Loading, "Searching places…");
        else if (_results is { Count: 0 })
            yield return new PaneStateControl("ski-no-results", PaneRegion.Main, PaneStateKind.Empty,
                "No places found. Try a nearby town or the mountain's name.");
        else if (_results is { Count: > 0 } results)
            yield return new PaneListControl("ski-search-results", PaneRegion.Main, "Choose a place", "ski-results-title",
                [.. results.Select(result => new PaneListRow(result.Id, result.Name, result.Detail, Actions:
                    [new("Choose", Bind(result, ChooseAsync)) { AccessibleLabel = $"Choose {Describe(result)}", Disabled = _writing }]))]);
    }

    private PaneListRow ResortRow(SavedSkiResort resort) => new(resort.Id, resort.Name, resort.Link?.Host, Actions:
    [
        new("Rename", Bind(resort, StartRenameAsync)) { AccessibleLabel = $"Rename {resort.Name}", Disabled = _writing },
        new("Remove", Bind(resort, RemoveAsync))
        {
            Kind = PaneActionKind.Destructive, AccessibleLabel = $"Remove {resort.Name}", Disabled = _writing,
        },
    ]);

    private static string Describe(SkiPlaceResult place) => place.Detail.Length == 0 ? place.Name : $"{place.Name}, {place.Detail}";

    private Task SetNameAsync(string name)
    {
        _name = name;
        return Task.CompletedTask;
    }

    private Task ChooseAsync(SkiPlaceResult place)
    {
        _chosen = place;
        _renaming = null;
        _name = place.Name;
        _link = "";
        _formError = _notice = _writeError = null;
        return Task.CompletedTask;
    }

    private Task StartRenameAsync(SavedSkiResort resort)
    {
        _renaming = resort;
        _chosen = null;
        _name = resort.Name;
        _formError = _notice = _writeError = null;
        return Task.CompletedTask;
    }

    private Task CancelFormAsync()
    {
        _chosen = null;
        _renaming = null;
        _formError = null;
        return Task.CompletedTask;
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var resorts = await Inputs.ListAsync(Lifetime);
            var search = await Inputs.ReadSearchAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            _resorts = resorts;
            _search = search;
            if (_renaming is { } renaming && !resorts.Any(resort => resort.Id == renaming.Id))
                _renaming = null;
            _loadFailed = false;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load saved ski resorts ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }

    private async Task SearchAsync()
    {
        if (_searching || _writing) return;
        var query = _query.Trim();
        _results = null;
        _searchFailed = false;
        _notice = _writeError = null;
        if (query.Length is < 2 or > SkiResortSearch.MaxQueryLength)
        {
            _notice = $"Enter a place name (2–{SkiResortSearch.MaxQueryLength} characters).";
            return;
        }

        _searching = true;
        try
        {
            var results = await Inputs.SearchAsync(query, Lifetime);
            if (!Lifetime.IsCancellationRequested)
                _results = results;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (ProviderDisabledException)
        {
            await LoadAsync();
        }
        catch (Exception ex) when (ex is SkiPlaceSearchUnavailableException || Failures.IsTransient(ex))
        {
            Logger.LogWarning("Cannot search places for a ski resort ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested) _searchFailed = true;
        }
        finally
        {
            _searching = false;
        }
    }

    private Task AddAsync(SkiPlaceResult place)
    {
        if (!SkiResortRules.IsValidName(_name))
        {
            _formError = $"Enter a resort name of 1 to {SkiResortRules.MaxNameLength} characters.";
            return Task.CompletedTask;
        }
        if (!SkiResortRules.TryParseLink(_link, out var link))
        {
            _formError = "Enter a full link that starts with https://, or leave the conditions page blank.";
            return Task.CompletedTask;
        }

        var name = _name.Trim();
        return WriteAsync(async () =>
        {
            var (outcome, id) = await Inputs.AddAsync(new(name, place.Latitude, place.Longitude, place.Elevation, link), Lifetime);
            switch (outcome)
            {
                case AddSkiResortResult.Added:
                    _notice = $"Saved {name}.";
                    _chosen = null;
                    _results = null;
                    _query = "";
                    await FinishConnectionAddAsync(SkiResortsSection.SectionId,
                        (id ?? throw new InvalidOperationException("The saved resort has no ID.")).ToString(CultureInfo.InvariantCulture), _notice);
                    break;
                case AddSkiResortResult.LimitReached:
                    _writeError = "Your saved ski resorts are full. Remove one before adding another.";
                    break;
            }
        });
    }

    private Task RenameAsync(SavedSkiResort resort)
    {
        if (!SkiResortRules.IsValidName(_name))
        {
            _formError = $"Enter a resort name of 1 to {SkiResortRules.MaxNameLength} characters.";
            return Task.CompletedTask;
        }

        var name = _name.Trim();
        return WriteAsync(async () =>
        {
            if (await Inputs.RenameAsync(resort.Id, name, Lifetime))
                _notice = $"Renamed to {name}.";
            else
                _writeError = "This resort is no longer saved.";
            _renaming = null;
        });
    }

    private Task RemoveAsync(SavedSkiResort resort) => WriteAsync(async () =>
    {
        if (await Inputs.RemoveAsync(resort.Id, Lifetime))
            _notice = $"Removed {resort.Name}.";
        else
            _writeError = "This resort is no longer saved.";
        if (_renaming?.Id == resort.Id)
            _renaming = null;
    });

    private async Task WriteAsync(Func<Task> write)
    {
        if (_writing || _loadFailed) return;
        _writing = true;
        _formError = _writeError = _notice = null;
        try
        {
            await write();
            if (!Lifetime.IsCancellationRequested) await LoadAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot update saved ski resorts ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested) _writeError = "Couldn't update saved ski resorts. Try again.";
        }
        finally
        {
            _writing = false;
        }
    }

    private bool IsStoreFailure(Exception ex) => Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex);
}
