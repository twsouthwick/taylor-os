using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Components.Panes.Traffic;

/// <summary>
/// Shows current snapshots for the owner's saved cameras. Visible snapshots are re-read every <see cref="RefreshInterval"/>
/// while the pane is open, and on demand; the provider decides whether a read reuses its cached copy.
/// </summary>
public sealed class TrafficTab : ControlPane
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(2);

    private ITrafficPaneInputs Inputs => RequireUserFeature<ITrafficPaneInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private ILogger<TrafficTab> Logger { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;

    private TrafficPaneData? _data;
    private DateTimeOffset _readAt;
    private int _loadVersion;
    private bool _loadFailed, _refreshing;

    protected override async Task OnInitializedAsync()
    {
        Watch([ITrafficCameras.Changed, IUserProviders.Changed], LoadAsync);
        await LoadAsync();
        _ = RefreshPeriodicallyAsync();
    }

    private async Task RefreshPeriodicallyAsync()
    {
        using var timer = new PeriodicTimer(RefreshInterval, Clock);
        try
        {
            while (await timer.WaitForNextTickAsync(Lifetime))
            {
                await InvokeAsync(async () =>
                {
                    await LoadAsync();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
        {
            yield return new PaneStateControl("traffic-unavailable", PaneRegion.Main, PaneStateKind.Error,
                "Saved cameras are temporarily unavailable.", new("Try again", Handle(RefreshAsync)));
            yield break;
        }
        if (_data is not { } data)
        {
            yield return new PaneStateControl("traffic-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading camera snapshots…");
            yield break;
        }

        if (!data.Enabled)
        {
            yield return new PaneStateControl("traffic-provider-off", PaneRegion.Main, PaneStateKind.Notice,
                data.Sources.Count switch
                {
                    0 => "No traffic camera provider is available. Choose cameras in Settings to see snapshots.",
                    1 => $"The {data.Sources[0].Name} camera service isn't available on this server.",
                    _ => $"The {TrafficSourceNames.Join([.. data.Sources.Select(source => source.Name)])} camera services aren't available on this server.",
                },
                SettingsLink());
            yield break;
        }
        foreach (var source in data.Sources.Where(source => !source.Enabled))
            yield return new PaneStateControl($"traffic-source-off-{source.Id}", PaneRegion.Main, PaneStateKind.Notice,
                $"The {source.Name} camera service isn't available on this server, so its cameras aren't shown.");
        if (data.Cameras.Count == 0)
        {
            yield return new PaneStateControl("traffic-empty", PaneRegion.Main, PaneStateKind.Empty,
                "No active cameras yet. Save or resume a camera in Settings to see its snapshot here.", SettingsLink());
            yield break;
        }

        yield return new PaneButtonControl("traffic-refresh", PaneRegion.CommandActions, new("Refresh", Handle(RefreshAsync))
        {
            Kind = PaneActionKind.Refresh,
            AccessibleLabel = "Refresh camera snapshots",
            Busy = _refreshing,
            Disabled = _refreshing,
        });
        foreach (var camera in data.Cameras)
            yield return PaneControl.For<TrafficSnapshotCard, TrafficSnapshotControl>($"traffic-camera-{camera.Id}", PaneRegion.Main,
                new(camera, _readAt));
    }

    private PaneButton SettingsLink() =>
        new("Choose traffic cameras", default) { Href = Routes.Href(TrafficCamerasSection.Destination()), SameTab = true };

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            await LoadAsync();
        }
        finally
        {
            _refreshing = false;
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
            _readAt = Clock.GetUtcNow();
            _loadFailed = false;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load traffic camera snapshots ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }
}
