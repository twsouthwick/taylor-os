using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Components.Panes.Layout;
using TayOs.Mountains;

namespace TayOs.Components.Panes.Ski;

/// <summary>One saved resort's card: its regions are the registered ones whose feature the resort has, in order.</summary>
public sealed record SkiResortCardControl(ISkiResort Resort, SkiElevationUnit Unit, IReadOnlyList<ISkiResortCardRegion> Regions);

/// <summary>Shows a card for each of the owner's saved ski resorts.</summary>
public sealed class SkiTab : ControlPane
{
    private ISkiPaneInputs Inputs => RequireUserFeature<ISkiPaneInputs>();
    [Inject] private IEnumerable<ISkiResortCardRegion> Regions { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<SkiTab> Logger { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;

    private IReadOnlyList<ISkiResort>? _resorts;
    private SkiElevationUnit? _unitChoice, _localeUnit;
    private int _loadVersion;
    private bool _loadFailed;

    protected override async Task OnInitializedAsync()
    {
        Watch([ISkiResorts.Changed, .. Inputs.ReloadTopics], LoadAsync);
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        var unit = await SkiUnits.ReadLocaleDefaultAsync(Js, Logger, Lifetime);
        if (Lifetime.IsCancellationRequested || unit == _localeUnit) return;
        _localeUnit = unit;
        StateHasChanged();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
        {
            yield return new PaneStateControl("ski-unavailable", PaneRegion.Main, PaneStateKind.Error,
                "Saved ski resorts are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_resorts is not { } resorts)
        {
            yield return new PaneStateControl("ski-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading ski resorts…");
            yield break;
        }
        if (resorts.Count == 0)
        {
            yield return new PaneStateControl("ski-empty", PaneRegion.Main, PaneStateKind.Empty,
                "No ski resorts yet. Add the resorts you ski in Connections to see them here.",
                new("Add ski resorts", default) { Href = Routes.Href(SkiResortsSection.Destination()), SameTab = true });
            yield break;
        }

        var unit = SkiUnits.Effective(_unitChoice, _localeUnit);
        var regions = Regions.OrderBy(region => region.Order).ToArray();
        foreach (var resort in resorts)
            yield return PaneControl.For<SkiResortCard, SkiResortCardControl>($"ski-resort-{resort.Id}", PaneRegion.Main,
                new(resort, unit, [.. regions.Where(region => region.Applies(resort))]));
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var resorts = await Inputs.ListAsync(Lifetime);
            var unit = await Inputs.ReadUnitAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            _resorts = resorts;
            _unitChoice = unit;
            _loadFailed = false;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load saved ski resorts ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }
}
