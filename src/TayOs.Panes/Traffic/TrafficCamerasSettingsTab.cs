using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

/// <summary>Searches the traffic camera catalog and adds or removes the owner's saved cameras.</summary>
public sealed class TrafficCamerasSettingsTab : ControlPane
{
    private ITrafficSettingsInputs Inputs => RequireUserFeature<ITrafficSettingsInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<TrafficCamerasSettingsTab> Logger { get; set; } = default!;

    private TrafficSettingsData? _data;
    private IReadOnlyList<TrafficCameraListing>? _results;
    private int _loadVersion;
    private bool _loadFailed, _searching, _searchFailed, _writing;
    private string _query = "", _searched = "";
    private string? _searchNotice, _writeError, _notice;

    private bool AtLimit => _data?.Cameras.Count >= ITrafficCameras.MaxCameras;

    protected override Task OnInitializedAsync()
    {
        Watch([ITrafficCameras.Changed, IUserProviders.Changed], LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("traffic-help", PaneRegion.Intro,
            $"Save up to {ITrafficCameras.MaxCameras} traffic cameras to follow. Searching doesn't follow a camera or show images.");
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
                [.. data.Cameras.Select(camera => new PaneListRow(camera.Id, camera.Name,
                    Status: camera.ResumeRequired ? new("Paused", StatusTone.Warning)
                        : camera.NoLongerListed ? new($"No longer listed by {data.ProviderName}", StatusTone.Warning) : null,
                    Actions: CameraActions(camera, data.Enabled)))]);

        if (!data.Enabled)
            yield break;

        if (AtLimit)
            yield return new PaneStateControl("traffic-limit", PaneRegion.Main, PaneStateKind.Notice,
                $"You've saved {ITrafficCameras.MaxCameras} cameras, the most you can keep. Remove one to add another.");
        foreach (var control in SearchControls(data.ProviderName!))
            yield return control;
    }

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

    private IEnumerable<PaneControl> SearchControls(string provider)
    {
        yield return PaneControl.For<TrafficCameraSearch, TrafficSearchControl>("traffic-search", PaneRegion.Main,
            new(_query, _searching, provider, Handle<string>(query => { _query = query; return Task.CompletedTask; }),
                Handle(SearchAsync)));
        if (_searchNotice is { } notice)
            yield return new PaneStateControl("traffic-search-notice", PaneRegion.Main, PaneStateKind.Notice, notice);
        else if (_searchFailed)
            yield return new PaneStateControl("traffic-search-error", PaneRegion.Main, PaneStateKind.Error,
                $"{provider}'s camera list is temporarily unavailable. Try again shortly.");
        else if (_searching)
            yield return new PaneStateControl("traffic-searching", PaneRegion.Main, PaneStateKind.Loading, "Searching cameras…");
        else if (_results is { Count: 0 })
            yield return new PaneStateControl("traffic-no-results", PaneRegion.Main, PaneStateKind.Empty,
                $"No cameras match “{_searched}”. Try a route such as I-90 or part of a place name.");
        else if (_results is { Count: > 0 } results)
        {
            var saved = _data!.Cameras.Select(camera => camera.CatalogId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            yield return new PaneListControl("traffic-search-results", PaneRegion.Main, "Matching cameras", "traffic-results-title",
                [.. results.Select(camera =>
                {
                    var isSaved = saved.Contains(camera.CameraId);
                    return new PaneListRow(camera.CameraId, camera.Name, Actions:
                        [new(isSaved ? "Saved" : "Add", Bind(camera, AddAsync))
                        {
                            AccessibleLabel = isSaved ? $"{camera.Name} is saved" : $"Add {camera.Name}",
                            Disabled = _writing || isSaved || AtLimit,
                        }]);
                })]);
            if (results.Count >= ITrafficCameraCatalog.MaxResults)
                yield return new PaneTextControl("traffic-results-limit", PaneRegion.Main,
                    $"Showing the first {ITrafficCameraCatalog.MaxResults} matches. Add more words to narrow the search.");
        }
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
