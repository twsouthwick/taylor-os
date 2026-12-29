using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

/// <summary>Searches and browses the traffic camera catalog and manages the owner's saved cameras.</summary>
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
    private int _loadVersion;
    private int _browseVersion;
    private bool _loadFailed, _searching, _searchFailed, _writing;
    private bool _browsing, _browseBusy, _browseFailed;
    private string _query = "", _searched = "";
    private string? _searchNotice, _writeError, _notice;

    private bool AtLimit => _data?.Cameras.Count >= ITrafficCameras.MaxCameras;

    protected override Task OnInitializedAsync()
    {
        Watch([ITrafficCameras.Changed, IUserProviders.Changed], LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection)
    {
        if (selection.Kind is ConnectionDetailKind.Add or ConnectionDetailKind.Group)
        {
            foreach (var control in DescribeControls().Where(control => control.Id is not ("traffic-saved-empty" or "traffic-saved-cameras")))
                yield return control;
            yield break;
        }

        foreach (var control in DescribeControls().Where(control => control.Id is "traffic-write-error" or "traffic-write-notice"
            or "traffic-loading" or "traffic-unavailable" or "traffic-provider-off"))
            yield return control;

        if (_loadFailed || _data is not { } data)
            yield break;
        if (data.Cameras.FirstOrDefault(camera => camera.Id.ToString(CultureInfo.InvariantCulture) == selection.ItemId) is { } camera)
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
                data.ProviderName is { } provider
                    ? $"The {provider} camera catalog isn't available on this server."
                    : "No traffic camera provider is available.",
                new("Open Traffic providers", default) { Href = SettingsPaneView.ProviderGroupHref(TrafficCamerasSection.GroupId), SameTab = true });

        if (data.Cameras.Count == 0)
            yield return new PaneStateControl("traffic-saved-empty", PaneRegion.Main, PaneStateKind.Empty,
                data.Enabled ? "No saved cameras yet. Search by name or route to add one." : "No saved cameras yet.");
        else
            yield return new PaneListControl("traffic-saved-cameras", PaneRegion.Main,
                $"Saved cameras ({data.Cameras.Count} of {ITrafficCameras.MaxCameras})", "traffic-saved-title",
                [.. data.Cameras.Select(camera => CameraRow(camera, data))]);

        if (!data.Enabled)
            yield break;

        if (AtLimit)
            yield return new PaneStateControl("traffic-limit", PaneRegion.Main, PaneStateKind.Notice,
                $"You've saved {ITrafficCameras.MaxCameras} cameras, the most you can keep. Remove one to add another.");
        var saved = data.Cameras.Select(camera => camera.CatalogId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        PaneButton AddAction(TrafficCameraListing camera) => CameraAddAction(camera, saved);

        if (data.SupportsBrowsing)
            yield return PaneControl.For<TrafficCameraBrowse, TrafficBrowseControl>("traffic-browse-picker", PaneRegion.Main,
                new(_browsing, _browseBusy, _groups, _group?.Id, Handle<bool>(SetBrowseModeAsync), Handle<string>(SelectGroupAsync)));
        var controls = _browsing && data.SupportsBrowsing
            ? BrowseControls(data.ProviderName!, AddAction)
            : SearchControls(data.ProviderName!, AddAction);
        foreach (var control in controls)
            yield return control;
    }

    private PaneListRow CameraRow(TrafficCameraRow camera, TrafficSettingsData data) =>
        new(camera.Id, camera.Name,
            Status: TrafficConnections.Attention(camera, data.ProviderName) is { } attention ? new(attention.Label, StatusTone.Warning) : null,
            Actions: CameraActions(camera, data.Enabled));

    private IReadOnlyList<PaneButton> CameraActions(TrafficCameraRow camera, bool canSearch)
    {
        List<PaneButton> buttons = [];
        if (camera.ResumeRequired && canSearch && camera.CatalogId is not null)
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
        var isSaved = saved.Contains(camera.CameraId);
        return new(isSaved ? "Saved" : "Add", Bind(camera, AddAsync))
        {
            AccessibleLabel = isSaved ? $"{camera.Name} is saved" : $"Add {camera.Name}",
            Disabled = _writing || isSaved || AtLimit,
        };
    }

    private IEnumerable<PaneControl> SearchControls(string provider, Func<TrafficCameraListing, PaneButton> addAction)
    {
        yield return PaneControl.For<TrafficCameraSearch, TrafficSearchControl>("traffic-search", PaneRegion.Main,
            new(_query, _searching, provider, Handle<string>(query => { _query = query; return Task.CompletedTask; }),
                Handle(SearchAsync)));
        if (_searchNotice is { } notice)
            yield return new PaneStateControl("traffic-search-notice", PaneRegion.Main, PaneStateKind.Notice, notice);
        else if (_searchFailed)
            yield return CatalogError("traffic-search-error", provider);
        else if (_searching)
            yield return new PaneStateControl("traffic-searching", PaneRegion.Main, PaneStateKind.Loading, "Searching cameras…");
        else if (_results is { Count: 0 })
            yield return new PaneStateControl("traffic-no-results", PaneRegion.Main, PaneStateKind.Empty,
                $"No cameras match “{_searched}”. Try a route such as I-90 or part of a place name.");
        else if (_results is { Count: > 0 } results)
        {
            yield return new PaneListControl("traffic-search-results", PaneRegion.Main, "Matching cameras", "traffic-results-title",
                [.. results.Select(camera => new PaneListRow(camera.CameraId, camera.Name, Actions: [addAction(camera)]))]);
            if (results.Count >= ITrafficCameraCatalog.MaxResults)
                yield return new PaneTextControl("traffic-results-limit", PaneRegion.Main,
                    $"Showing the first {ITrafficCameraCatalog.MaxResults} matches. Add more words to narrow the search.");
        }
    }

    private IEnumerable<PaneControl> BrowseControls(string provider, Func<TrafficCameraListing, PaneButton> addAction)
    {
        if (_browseFailed)
            yield return CatalogError("traffic-browse-error", provider) with
            {
                Action = new("Try again", Handle(() => _group is { } selected ? SelectGroupAsync(selected.Id) : LoadGroupsAsync())),
            };
        else if (_browseBusy)
            yield return new PaneStateControl("traffic-browse-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading camera catalog…");
        else if (_groups is { Count: 0 })
            yield return new PaneStateControl("traffic-groups-empty", PaneRegion.Main, PaneStateKind.Empty, "No camera groups are listed.");
        else if (_group is { } group && _groupCameras is { } cameras)
            yield return PaneControl.For<TrafficCameraGroupList, TrafficGroupControl>("traffic-group-cameras", PaneRegion.Main,
                new(group, cameras, addAction));
    }

    private static PaneStateControl CatalogError(string id, string provider) =>
        new(id, PaneRegion.Main, PaneStateKind.Error, $"{provider}'s camera list is temporarily unavailable. Try again shortly.");

    private Task SetBrowseModeAsync(bool browsing)
    {
        if (_browsing == browsing) return Task.CompletedTask;
        ResetBrowse();
        _browsing = browsing;
        return browsing ? LoadGroupsAsync() : Task.CompletedTask;
    }

    private Task LoadGroupsAsync() => ReadBrowseAsync(() => Inputs.ListGroupsAsync(Lifetime), groups => _groups = groups);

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
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var data = await Inputs.ReadAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            _data = data;
            _loadFailed = false;
            if (!data.Enabled || !data.SupportsBrowsing)
                ResetBrowse();
            if (!data.Enabled)
            {
                _results = null;
                _searchFailed = false;
                _searchNotice = null;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load saved traffic cameras ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }

    private async Task SearchAsync()
    {
        if (_searching) return;
        var query = _query.Trim();
        _results = null;
        _searchFailed = false;
        _searchNotice = null;
        if (query.Length == 0)
        {
            _searchNotice = "Enter part of a camera name or route, such as I-90, Snoqualmie or SR 520.";
            return;
        }

        _searching = true;
        try
        {
            var results = await Inputs.SearchAsync(query, Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            _results = results;
            _searched = query;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (TrafficCatalogUnavailableException)
        {
            if (!Lifetime.IsCancellationRequested) _searchFailed = true;
        }
        catch (ProviderDisabledException)
        {
            if (!Lifetime.IsCancellationRequested) await LoadAsync();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot check the traffic camera provider choice ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested) _searchFailed = true;
        }
        finally
        {
            _searching = false;
        }
    }

    private Task AddAsync(TrafficCameraListing camera) => WriteAsync(async () =>
    {
        switch (await Inputs.AddAsync(camera, Lifetime))
        {
            case AddTrafficCameraResult.Added:
                _notice = $"Added {camera.Name}.";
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
