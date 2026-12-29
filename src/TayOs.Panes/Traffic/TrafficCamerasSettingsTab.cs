using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;
using TayOs.Traffic;
using TayOs.Weather;

namespace TayOs.Components.Panes.Traffic;

/// <summary>Finds traffic cameras by name, route, or location and manages the owner's saved cameras.</summary>
public sealed class TrafficCamerasSettingsTab : ControlPane
{
    private ITrafficSettingsInputs Inputs => RequireUserFeature<ITrafficSettingsInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<TrafficCamerasSettingsTab> Logger { get; set; } = default!;

    private TrafficSettingsData? _data;
    private IReadOnlyList<TrafficCameraListing>? _results;
    private IReadOnlyList<TrafficCameraGroup>? _groups;
    private TrafficCameraGroup? _group;
    private IReadOnlyList<TrafficCameraListing>? _groupCameras;
    private readonly Stack<TrafficMapLevel> _mapLevels = new();
    private TrafficMapMarker? _mapSelection;
    private IReadOnlyList<TrafficNearbyPlace>? _nearby;
    private int _loadVersion;
    private int _browseVersion;
    private int _mapVersion, _nearbyVersion, _searchVersion;
    private bool _loadFailed, _searching, _searchFailed, _writing;
    private bool _browsing, _browseBusy, _browseFailed;
    private bool _mapping, _mapBusy, _nearbyFailed, _loadNearbyAfterRender;
    private string _query = "", _searched = "";
    private string? _searchNotice, _writeError, _notice;
    private IReadOnlyList<string> _searchUnavailable = [], _browseUnavailable = [], _mapUnavailable = [], _nearbyUnavailable = [];

    private bool AtLimit => _data?.Cameras.Count >= ITrafficCameras.MaxCameras;
    private bool ShowsCatalog => ConnectionDetailSelection?.Kind != ConnectionDetailKind.Row;

    protected override Task OnInitializedAsync()
    {
        Watch([ITrafficCameras.Changed, ITrafficPreferences.Changed, IUserProviders.Changed], LoadAsync);
        if (ShowsCatalog)
            Watch(IUserWeatherPlaces.Changed, LoadNearbyAsync);
        return LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_loadNearbyAfterRender) return;
        _loadNearbyAfterRender = false;
        await LoadNearbyAsync();
        if (!Lifetime.IsCancellationRequested)
            StateHasChanged();
    }

    protected override IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection)
    {
        if (selection.Kind is ConnectionDetailKind.Add or ConnectionDetailKind.Group)
        {
            foreach (var control in DescribeControls().Where(control => control.Id is not ("traffic-saved-empty" or "traffic-saved-cameras")))
                yield return control;
            yield break;
        }

        var selected = !_loadFailed && _data is { } loaded
            ? loaded.Cameras.FirstOrDefault(camera => camera.Id.ToString(CultureInfo.InvariantCulture) == selection.ItemId)
            : null;
        var sourceOff = selected is null ? null : $"traffic-source-off-{selected.Source}";
        foreach (var control in DescribeControls().Where(control => control.Id is "traffic-write-error" or "traffic-write-notice"
            or "traffic-loading" or "traffic-unavailable" or "traffic-provider-off" || control.Id == sourceOff))
            yield return control;

        if (_loadFailed || _data is not { } data)
            yield break;
        if (selected is { } camera)
            yield return new PaneListControl("traffic-camera", PaneRegion.Detail, "Saved camera", "traffic-camera-title", [CameraRow(camera, data)]);
        else
            yield return new PaneStateControl("traffic-camera-missing", PaneRegion.Detail, PaneStateKind.Notice, "This camera is no longer saved.");
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("traffic-help", PaneRegion.Intro,
            $"Save up to {ITrafficCameras.MaxCameras} traffic cameras to follow. The catalog doesn't show camera images.");
        if (_writeError is { } error)
            yield return new PaneStateControl("traffic-write-error", PaneRegion.Top, PaneStateKind.Error, error);
        if (_notice is { } notice)
            yield return new PaneStateControl("traffic-write-notice", PaneRegion.Top, PaneStateKind.Notice, notice);

        if (_loadFailed)
        {
            yield return new PaneStateControl("traffic-unavailable", PaneRegion.Main, PaneStateKind.Error,
                "Saved cameras are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_data is not { } data)
        {
            yield return new PaneStateControl("traffic-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading saved cameras…");
            yield break;
        }

        if (!data.Enabled)
            yield return new PaneStateControl("traffic-provider-off", PaneRegion.Main, PaneStateKind.Notice,
                data.Sources.Count switch
                {
                    0 => "No traffic camera provider is available.",
                    1 => $"The {data.Sources[0].Name} camera catalog isn't available on this server.",
                    _ => $"The {TrafficSourceNames.Join([.. data.Sources.Select(source => source.Name)])} camera catalogs aren't available on this server.",
                });
        foreach (var source in data.Sources.Where(source => !source.Enabled))
            yield return new PaneStateControl($"traffic-source-off-{source.Id}", PaneRegion.Main, PaneStateKind.Notice,
                data.Enabled ? $"The {source.Name} camera catalog isn't available. Cameras from other sources are still shown."
                    : $"The {source.Name} camera catalog isn't available.",
                new($"Manage {source.Name}", default)
                {
                    Href = ConnectionRoutes.Href(ConnectionRoutes.Service(TrafficCamerasSection.SectionId, source.Id)),
                    SameTab = true
                });

        if (data.Cameras.Count == 0)
            yield return new PaneStateControl("traffic-saved-empty", PaneRegion.Main, PaneStateKind.Empty,
                data.Enabled ? "No saved cameras yet. Find a camera to add one." : "No saved cameras yet.");
        else
            yield return new PaneListControl("traffic-saved-cameras", PaneRegion.Main,
                $"Saved cameras ({data.Cameras.Count} of {ITrafficCameras.MaxCameras})", "traffic-saved-title",
                [.. data.Cameras.Select(camera => CameraRow(camera, data))]);

        if (data.NearbyResortCameras is { } nearbyResorts && ShowsCatalog)
            yield return PaneControl.For<TrafficNearbyResorts, TrafficNearbyResortsControl>("traffic-nearby-resorts", PaneRegion.Main,
                new(nearbyResorts, _writing, Handle<bool>(SetNearbyResortsAsync)));

        if (!data.Enabled)
            yield break;

        if (AtLimit)
            yield return new PaneStateControl("traffic-limit", PaneRegion.Main, PaneStateKind.Notice,
                $"You've saved {ITrafficCameras.MaxCameras} cameras, the most you can keep. Remove one to add another.");
        var saved = data.Cameras.Where(camera => camera.SourceName is not null)
            .Select(camera => TrafficCameraKeys.Of(camera.Source, camera.CameraId)).ToHashSet(StringComparer.Ordinal);
        PaneButton AddAction(TrafficCameraListing camera) => CameraAddAction(camera, saved);
        var enabled = data.Sources.Where(source => source.Enabled).Select(source => source.Name).ToArray();

        yield return PaneControl.For<TrafficCameraBrowse, TrafficBrowseControl>("traffic-browse-picker", PaneRegion.Main,
            new(_browsing, _browseBusy, _groups, _group?.Id, Handle<bool>(SetBrowseModeAsync), Handle<string>(SelectGroupAsync))
            { SupportsBrowsing = data.SupportsBrowsing, Mapping = _mapping, ShowMap = Handle(ShowMapAsync) });

        var controls = _mapping ? MapControls(saved, AddAction)
            : _browsing ? BrowseControls(enabled, AddAction) : SearchControls(enabled, AddAction);
        foreach (var control in controls)
            yield return control;
        foreach (var control in NearbyControls(AddAction))
            yield return control;
    }

    private PaneListRow CameraRow(TrafficCameraRow camera, TrafficSettingsData data) =>
        new(camera.Id, camera.Name, Source: camera.SourceName,
            Status: TrafficConnections.Attention(camera, data.Source(camera.Source)) is { } attention ? new(attention.Label, StatusTone.Warning) : null,
            Actions: CameraActions(camera, data.Source(camera.Source)?.Enabled == true));

    private IReadOnlyList<PaneButton> CameraActions(TrafficCameraRow camera, bool sourceEnabled)
    {
        List<PaneButton> buttons = [];
        if (camera.ResumeRequired && sourceEnabled)
            buttons.Add(new("Resume", Bind(camera, ResumeAsync))
                { AccessibleLabel = $"Resume {camera.Name}", Disabled = _writing });
        buttons.Add(new("Remove", Bind(camera, RemoveAsync))
        {
            Kind = PaneActionKind.Destructive,
            AccessibleLabel = $"Remove {camera.Name}",
            Disabled = _writing,
        });
        return buttons;
    }

    private PaneButton CameraAddAction(TrafficCameraListing camera, HashSet<string> saved)
    {
        var isSaved = saved.Contains(TrafficCameraKeys.Of(camera));
        return new(isSaved ? "Saved" : "Add", Bind(camera, AddAsync))
        {
            AccessibleLabel = isSaved ? $"{camera.Name} is saved" : $"Add {camera.Name}",
            Disabled = _writing || isSaved || AtLimit,
        };
    }

    private IEnumerable<PaneControl> SearchControls(IReadOnlyList<string> sources, Func<TrafficCameraListing, PaneButton> addAction)
    {
        yield return PaneControl.For<TrafficCameraSearch, TrafficSearchControl>("traffic-search", PaneRegion.Main,
            new(_query, _searching, sources, Handle<string>(query => { _query = query; return Task.CompletedTask; }),
                Handle(SearchAsync)));
        if (_searchNotice is { } notice)
            yield return new PaneStateControl("traffic-search-notice", PaneRegion.Main, PaneStateKind.Notice, notice);
        else if (_searchFailed)
            yield return CatalogError("traffic-search-error", sources);
        else if (_searching)
            yield return new PaneStateControl("traffic-searching", PaneRegion.Main, PaneStateKind.Loading, "Searching cameras…");
        else
        {
            if (SourceNotice("traffic-search-partial", _searchUnavailable) is { } partial)
                yield return partial;
            if (_results is { Count: 0 })
                yield return new PaneStateControl("traffic-no-results", PaneRegion.Main, PaneStateKind.Empty,
                    $"No cameras match “{_searched}”. Try a route number or part of a place name.");
            else if (_results is { Count: > 0 } results)
            {
                yield return new PaneListControl("traffic-search-results", PaneRegion.Main, "Matching cameras", "traffic-results-title",
                    [.. results.Select(camera => new PaneListRow(TrafficCameraKeys.Of(camera), camera.Name, Source: SourceName(camera),
                        Actions: [addAction(camera)]))]);
                if (results.GroupBy(camera => camera.Source).Any(source => source.Count() >= ITrafficCameraCatalog.MaxResults))
                    yield return new PaneTextControl("traffic-results-limit", PaneRegion.Main,
                        $"Showing the first {ITrafficCameraCatalog.MaxResults} matches. Add more words to narrow the search.");
            }
        }
    }

    private string? SourceName(TrafficCameraListing camera) => _data?.Source(camera.Source)?.Name;

    /// <summary>A selected group is read from its own source only, so its failure names just that source.</summary>
    private string? GroupSourceName(TrafficCameraGroup? group) =>
        group is not null && TrafficCameraKeys.TrySplit(group.Id, out var source, out _) ? _data?.Source(source)?.Name : null;

    /// <summary>Notes the enabled sources that couldn't be read while results from the others are shown.</summary>
    private static PaneStateControl? SourceNotice(string id, IReadOnlyList<string> unavailable) => unavailable.Count == 0 ? null
        : new(id, PaneRegion.Main, PaneStateKind.Notice, unavailable.Count == 1
            ? $"The {unavailable[0]} camera list is temporarily unavailable. Cameras from other sources are shown."
            : $"The {TrafficSourceNames.Join(unavailable)} camera lists are temporarily unavailable. Cameras from other sources are shown.");

    private IEnumerable<PaneControl> BrowseControls(IReadOnlyList<string> sources, Func<TrafficCameraListing, PaneButton> addAction)
    {
        if (SourceNotice("traffic-browse-partial", _browseUnavailable) is { } partial && !_browseFailed && !_browseBusy)
            yield return partial;
        if (_browseFailed)
            yield return CatalogError("traffic-browse-error", GroupSourceName(_group) is { } groupSource ? [groupSource] : sources) with
            {
                Action = new("Try again", Handle(() => _group is { } selected ? SelectGroupAsync(selected.Id) : LoadGroupsAsync())),
            };
        else if (_browseBusy)
            yield return new PaneStateControl("traffic-browse-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading camera catalog…");
        else if (_groups is { Count: 0 })
            yield return new PaneStateControl("traffic-groups-empty", PaneRegion.Main, PaneStateKind.Empty, "No camera groups are listed.");
        else if (_group is { } group && _groupCameras is { } cameras)
            yield return PaneControl.For<TrafficCameraGroupList, TrafficGroupControl>("traffic-group-cameras", PaneRegion.Main,
                new(group, cameras, addAction) { SourceName = SourceName });
    }

    private IEnumerable<PaneControl> MapControls(IReadOnlySet<string> saved, Func<TrafficCameraListing, PaneButton> addAction)
    {
        if (_mapBusy)
            yield return new PaneStateControl("traffic-map-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading camera locations…");
        else if (!_mapLevels.TryPeek(out var level) || level.Markers.Count == 0)
            yield return new PaneStateControl("traffic-map-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "Camera locations are unavailable.", new("Try again", Handle(LoadMapAsync)));
        else
        {
            if (SourceNotice("traffic-map-partial", _mapUnavailable) is { } partial)
                yield return partial;
            var selection = _mapSelection is { } pin
                ? new PaneListControl("traffic-map-selection", PaneRegion.Main, "Cameras at this pin", "traffic-map-selection-title",
                    [.. pin.Cameras.Select(camera => new PaneListRow(TrafficCameraKeys.Of(camera), camera.Name, Source: SourceName(camera),
                        Actions: [addAction(camera)]))])
                : null;
            yield return PaneControl.For<TrafficCameraMap, TrafficMapControl>("traffic-map", PaneRegion.Main,
                new(level.Markers, level.Outlines, saved, level.Label, _mapSelection?.Id, selection, Handle<string>(SelectMarkerAsync),
                    _mapLevels.Count > 1 || selection is not null ? Handle(MapBackAsync) : default));
        }
    }

    private IEnumerable<PaneControl> NearbyControls(Func<TrafficCameraListing, PaneButton> addAction)
    {
        if (_nearbyFailed)
            yield return new PaneStateControl("traffic-nearby-unavailable", PaneRegion.Main, PaneStateKind.Notice,
                "Nearby cameras are temporarily unavailable.", new("Try again", Handle(LoadNearbyAsync)));
        if (_nearby is not { Count: > 0 } places)
            yield break;

        yield return new PaneTextControl("traffic-nearby", PaneRegion.Main, "Near my saved places");
        if (SourceNotice("traffic-nearby-partial", _nearbyUnavailable) is { } partial)
            yield return partial;
        foreach (var place in places)
            yield return new PaneListControl($"traffic-nearby-{place.Id}", PaneRegion.Main, place.Name, $"traffic-nearby-title-{place.Id}",
                place.Cameras.Count == 0 ? [new(place.Id, $"No cameras within {TrafficNearbyPlace.RadiusKm} km")]
                    : [.. place.Cameras.Select(entry => new PaneListRow(TrafficCameraKeys.Of(entry.Camera), entry.Camera.Name,
                        $"{entry.DistanceKm:0.0} km", SourceName(entry.Camera), Actions: [addAction(entry.Camera)]))]);
    }

    private static PaneStateControl CatalogError(string id, IReadOnlyList<string> sources) =>
        new(id, PaneRegion.Main, PaneStateKind.Error, sources.Count == 1
            ? $"{sources[0]}'s camera list is temporarily unavailable. Try again shortly."
            : $"The {TrafficSourceNames.Join(sources)} camera lists are temporarily unavailable. Try again shortly.");

    private Task SetBrowseModeAsync(bool browsing)
    {
        if (!_mapping && _browsing == browsing) return Task.CompletedTask;
        ResetMap();
        ResetBrowse();
        _browsing = browsing;
        return browsing ? LoadGroupsAsync() : Task.CompletedTask;
    }

    private Task LoadGroupsAsync() => ReadBrowseAsync(() => Inputs.ListGroupsAsync(Lifetime), groups =>
    {
        _groups = groups.Items;
        _browseUnavailable = groups.Unavailable;
    });

    private Task SelectGroupAsync(string groupId)
    {
        _group = _groups?.FirstOrDefault(group => group.Id == groupId);
        _groupCameras = null;
        _browseFailed = false;
        return _group is { } selected
            ? ReadBrowseAsync(() => Inputs.ListGroupAsync(selected.Id, Lifetime), cameras => _groupCameras = cameras)
            : Task.CompletedTask;
    }

    private async Task ReadBrowseAsync<T>(Func<Task<T>> read, Action<T> apply)
    {
        var version = ++_browseVersion;
        _browseBusy = true;
        _browseFailed = false;
        try
        {
            var result = await read();
            if (IsCurrent()) apply(result);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (ProviderDisabledException)
        {
            if (IsCurrent()) await LoadAsync();
        }
        catch (TrafficCatalogUnavailableException)
        {
            if (IsCurrent()) _browseFailed = true;
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot browse the traffic camera catalog ({FailureType}).", ex.GetType().Name);
            if (IsCurrent()) _browseFailed = true;
        }
        finally
        {
            if (IsCurrent()) _browseBusy = false;
        }

        bool IsCurrent() => !Lifetime.IsCancellationRequested && version == _browseVersion;
    }

    private void ResetBrowse()
    {
        _browseVersion++;
        _browsing = _browseBusy = _browseFailed = false;
        _groups = null;
        _group = null;
        _groupCameras = null;
        _browseUnavailable = [];
    }

    private Task ShowMapAsync()
    {
        if (_mapping) return Task.CompletedTask;
        ResetBrowse();
        _mapping = true;
        return LoadMapAsync();
    }

    private async Task LoadMapAsync()
    {
        var version = ++_mapVersion;
        _mapBusy = true;
        _mapLevels.Clear();
        _mapUnavailable = [];
        try
        {
            var cameras = await Inputs.ListLocatedAsync(Lifetime);
            if (IsCurrent())
            {
                _mapLevels.Push(TrafficMapLevel.Create(cameras.Items));
                _mapUnavailable = cameras.Unavailable;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (ProviderDisabledException)
        {
            if (IsCurrent()) await LoadAsync();
        }
        catch (TrafficCatalogUnavailableException) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load traffic camera locations ({FailureType}).", ex.GetType().Name);
        }
        finally
        {
            if (IsCurrent()) _mapBusy = false;
        }

        bool IsCurrent() => !Lifetime.IsCancellationRequested && version == _mapVersion;
    }

    private Task SelectMarkerAsync(string id)
    {
        if (!_mapLevels.TryPeek(out var level) || level.Markers.FirstOrDefault(marker => marker.Id == id) is not { } pin)
            return Task.CompletedTask;
        if (pin.CanZoom)
        {
            _mapSelection = null;
            _mapLevels.Push(TrafficMapLevel.Create(pin.Cameras, zoomed: true));
        }
        else
            _mapSelection = _mapSelection?.Id == id ? null : pin;
        return Task.CompletedTask;
    }

    private Task MapBackAsync()
    {
        if (_mapSelection is not null)
            _mapSelection = null;
        else if (_mapLevels.Count > 1)
            _mapLevels.Pop();
        return Task.CompletedTask;
    }

    private void ResetMap()
    {
        _mapVersion++;
        _mapping = _mapBusy = false;
        _mapLevels.Clear();
        _mapSelection = null;
        _mapUnavailable = [];
    }

    private async Task LoadNearbyAsync()
    {
        if (_data?.Enabled != true || _loadFailed) return;
        var version = ++_nearbyVersion;
        try
        {
            var nearby = await Inputs.ListNearbyAsync(Lifetime);
            if (!IsCurrent()) return;
            _nearby = nearby.Items;
            _nearbyUnavailable = nearby.Unavailable;
            _nearbyFailed = false;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (ProviderDisabledException)
        {
            if (IsCurrent()) await LoadAsync();
        }
        catch (TrafficCatalogUnavailableException)
        {
            if (IsCurrent()) Unavailable();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load cameras near saved places ({FailureType}).", ex.GetType().Name);
            if (IsCurrent()) Unavailable();
        }

        bool IsCurrent() => !Lifetime.IsCancellationRequested && version == _nearbyVersion;

        void Unavailable()
        {
            _nearby = null;
            _nearbyUnavailable = [];
            _nearbyFailed = true;
        }
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var data = await Inputs.ReadAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            var sourcesChanged = _data is { } previous && !EnabledSources(previous).SetEquals(EnabledSources(data));
            _loadNearbyAfterRender = ShowsCatalog && data.Enabled
                && (_loadNearbyAfterRender || _data?.Enabled != true || _loadFailed || sourcesChanged);
            _data = data;
            _loadFailed = false;
            if (!data.Enabled || !data.SupportsBrowsing)
                ResetBrowse();
            if (!data.Enabled || sourcesChanged)
            {
                // Results from a source that was turned off must not stay addable, and a newly enabled source must be read.
                _nearbyVersion++;
                _nearby = null;
                _nearbyUnavailable = [];
                _nearbyFailed = false;
                ResetSearch();
            }
            if (!data.Enabled)
                ResetMap();
            else if (sourcesChanged)
            {
                if (_mapping)
                {
                    _mapSelection = null;
                    await LoadMapAsync();
                }
                else if (_browsing)
                {
                    ResetBrowse();
                    _browsing = true;
                    await LoadGroupsAsync();
                }
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load saved traffic cameras ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }

    private static HashSet<string> EnabledSources(TrafficSettingsData data) =>
        data.Sources.Where(source => source.Enabled).Select(source => source.Id).ToHashSet(StringComparer.Ordinal);

    private void ResetSearch()
    {
        _searchVersion++;
        _searching = _searchFailed = false;
        _results = null;
        _searchUnavailable = [];
        _searchNotice = null;
    }

    private async Task SearchAsync()
    {
        if (_searching) return;
        var query = _query.Trim();
        ResetSearch();
        if (query.Length == 0)
        {
            _searchNotice = "Enter part of a camera name or route, such as a city or highway number.";
            return;
        }

        var version = _searchVersion;
        _searching = true;
        try
        {
            var results = await Inputs.SearchAsync(query, Lifetime);
            if (!IsCurrent()) return;
            _results = results.Items;
            _searchUnavailable = results.Unavailable;
            _searched = query;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (TrafficCatalogUnavailableException)
        {
            if (IsCurrent()) _searchFailed = true;
        }
        catch (ProviderDisabledException)
        {
            if (IsCurrent()) await LoadAsync();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot check the traffic camera provider choice ({FailureType}).", ex.GetType().Name);
            if (IsCurrent()) _searchFailed = true;
        }
        finally
        {
            if (version == _searchVersion) _searching = false;
        }

        bool IsCurrent() => !Lifetime.IsCancellationRequested && version == _searchVersion;
    }

    private Task AddAsync(TrafficCameraListing camera) => WriteAsync(async () =>
    {
        var (outcome, id) = await Inputs.AddAsync(camera, Lifetime);
        switch (outcome)
        {
            case AddTrafficCameraResult.Added:
                _notice = $"Added {camera.Name}.";
                await FinishConnectionAddAsync(TrafficCamerasSection.SectionId,
                    (id ?? throw new InvalidOperationException("The saved camera has no ID.")).ToString(CultureInfo.InvariantCulture), _notice);
                break;
            case AddTrafficCameraResult.AlreadySaved:
                _notice = $"{camera.Name} is already saved.";
                break;
            case AddTrafficCameraResult.LimitReached:
                _writeError = $"You can save up to {ITrafficCameras.MaxCameras} cameras. Remove one before adding another.";
                break;
        }
    });

    private Task RemoveAsync(TrafficCameraRow camera) => WriteAsync(async () =>
    {
        if (await Inputs.RemoveAsync(camera.Id, Lifetime))
            _notice = $"Removed {camera.Name}.";
        else
            _writeError = "That camera is no longer saved.";
    });

    private Task ResumeAsync(TrafficCameraRow camera) => WriteAsync(async () =>
    {
        if (await Inputs.ResumeAsync(camera.Id, Lifetime))
            _notice = $"Resumed {camera.Name}.";
        else
            _writeError = "That camera is no longer paused or saved.";
    });

    private Task SetNearbyResortsAsync(bool show) => WriteAsync(async () =>
    {
        await Inputs.SetNearbyResortCamerasAsync(show, Lifetime);
        _notice = show ? "Ski resorts now show nearby traffic cameras." : "Ski resorts no longer show traffic cameras.";
    });

    private async Task WriteAsync(Func<Task> write)
    {
        if (_writing || _loadFailed) return;
        _writing = true;
        _writeError = _notice = null;
        try
        {
            await write();
            if (!Lifetime.IsCancellationRequested) await LoadAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot update saved traffic cameras ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested) _writeError = "Couldn't update saved cameras. Try again.";
        }
        finally
        {
            _writing = false;
        }
    }

    private bool IsStoreFailure(Exception ex) => Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex);
}
