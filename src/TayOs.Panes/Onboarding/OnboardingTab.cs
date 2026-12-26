using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;

namespace TayOs.Components.Panes.Onboarding;

public sealed class OnboardingTab : ControlPane
{
    [Inject] private IEnumerable<ISettingsSection> Sections { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<OnboardingTab> Logger { get; set; } = default!;

    private IOnboardingSource[] _sources = [];
    private IReadOnlyList<OnboardingContribution>? _contributions;
    private string _returnPath = "";
    private int _loadVersion;
    private int _noticeVersion;
    private bool _loadFailed, _saving;
    private string? _notice, _saveError;

    protected override Task OnInitializedAsync()
    {
        _sources = Sections.OfType<IOnboardingSource>().ToArray();
        _returnPath = Navigation is { } navigation && Routes.Href(navigation.Current) is { } href ? href[2..] : "";
        Watch([IUserProviders.Changed, IIntegrationProviderFeatures.Changed, .. _sources.SelectMany(source => source.ChangeTopics)],
            LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var ready = Context.DefaultPaneConfirmed && Routes.DefaultPaneId is { } id && Routes.LandingHref(id) is { } href
            ? new PaneButton($"Go to {Routes.DefaultPaneTitle}", default)
                { Href = href, SameTab = true, Kind = PaneActionKind.Primary } : null;
        var count = _loadFailed ? null : _contributions?.Sum(contribution => contribution.SourceCount);
        yield return PaneControl.For<OnboardingProgress, OnboardingProgress.Data>("setup-progress", PaneRegion.Intro,
            new(count, ready, _notice, _noticeVersion));

        if (_loadFailed)
            yield return new PaneStateControl("setup-read-error", PaneRegion.Top, PaneStateKind.Notice,
                "Some setup options couldn't be loaded.", new("Try again", Handle(LoadAsync)));
        if (_saveError is { } error)
            yield return new PaneStateControl("setup-save-error", PaneRegion.Top, PaneStateKind.Error, error);
        if (_contributions is null)
        {
            if (!_loadFailed && User is not null)
                yield return new PaneStateControl("setup-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading setup options…");
            yield break;
        }

        var recovery = _contributions.SelectMany(contribution => contribution.Recovery?.Invoke(Context.WorkItems) ?? []).ToArray();
        var setup = _contributions.Select(contribution => contribution.Setup).OfType<OnboardingCard>().ToArray();
        if (recovery.Length == 0 && setup.Length == 0 && ready is null && !_loadFailed)
            yield return new PaneStateControl("setup-unavailable", PaneRegion.Main, PaneStateKind.Empty,
                "No setup options are available on this server.");
        if (recovery.Length != 0)
            yield return PaneControl.For<OnboardingCards, OnboardingCards.Data>("setup-recovery", PaneRegion.Main,
                new(recovery, ready is null, _saving, Handle<IntegrationProvider>(EnableAsync)));
        if (setup.Length != 0)
            yield return PaneControl.For<OnboardingCards, OnboardingCards.Data>("setup-options", PaneRegion.Main,
                new(setup, ready is null && recovery.Length == 0, _saving, Handle<IntegrationProvider>(EnableAsync)));
    }

    private async Task LoadAsync()
    {
        if (User is not { } user)
            return;
        var version = ++_loadVersion;
        List<OnboardingContribution> contributions = [];
        var failed = false;
        try
        {
            var providers = await user.Providers.ListAsync(Lifetime);
            foreach (var source in _sources)
            {
                try
                {
                    contributions.Add(await source.ReadOnboardingAsync(user, providers, _returnPath, Lifetime));
                }
                catch (Exception exception) when (IsUnavailable(exception))
                {
                    Logger.LogWarning("Could not load a setup contribution ({FailureType}).", exception.GetType().Name);
                    failed = true;
                }
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Logger.LogWarning("Could not load setup provider choices ({FailureType}).", exception.GetType().Name);
            failed = true;
        }
        if (version == _loadVersion && !Lifetime.IsCancellationRequested)
        {
            _contributions = contributions;
            _loadFailed = failed;
        }
    }

    private async Task EnableAsync(IntegrationProvider provider)
    {
        if (_saving || User is not { } user)
            return;
        _saving = true;
        _saveError = null;
        try
        {
            await user.Providers.SetEnabledAsync(provider.Id, true, Lifetime);
            await LoadAsync();
            if (!Lifetime.IsCancellationRequested)
            {
                _notice = $"{provider.DisplayName} is enabled.";
                _noticeVersion++;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Logger.LogWarning("Could not save the setup provider choice ({FailureType}).", exception.GetType().Name);
            _saveError = $"Couldn't enable {provider.DisplayName}. Try again.";
        }
        finally
        {
            _saving = false;
        }
    }

    private bool IsUnavailable(Exception exception) => exception is not OperationCanceledException
        && (Failures.IsTransient(exception) || Failures.IsSavedDataUnavailable(exception));
}
