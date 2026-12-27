using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;

namespace TayOs.Components.Panes.Providers;

public sealed class ProvidersSection : SettingsSectionView<ProvidersTab>
{
    public override string Id => SettingsPaneView.ProvidersSection;
    public override string Title => "Providers";
    public override string Icon => "◈";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
}

public sealed class ProvidersTab : ControlPane
{
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<ProvidersTab> Logger { get; set; } = default!;

    private IReadOnlyList<IntegrationProviderChoice> _choices = [];
    private IReadOnlyDictionary<string, IReadOnlyList<IntegrationFeatureChoice>> _features =
        new Dictionary<string, IReadOnlyList<IntegrationFeatureChoice>>();
    private bool _loading = true;
    private bool _saving;
    private string? _error;
    private int _loadVersion;

    protected override Task OnInitializedAsync()
    {
        Watch([IUserProviders.Changed, IIntegrationProviderFeatures.Changed], LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("provider-choice-help", PaneRegion.Intro,
            "Providers are off until you enable them. Enabling a provider does not connect accounts, grant access, or supply credentials.");
        if (_error is { } error)
            yield return new PaneStateControl("provider-choice-error", PaneRegion.Main, PaneStateKind.Notice, error,
                new("Try again", Handle(LoadAsync)));
        if (_loading)
        {
            yield return new PaneStateControl("loading-providers", PaneRegion.Main, PaneStateKind.Loading, "Loading providers…");
            yield break;
        }
        if (_choices.Count == 0 && _error is null)
            yield return new PaneStateControl("no-providers", PaneRegion.Main, PaneStateKind.Empty, "No providers are registered.");

        foreach (var choice in _choices)
        {
            yield return new PaneButtonControl($"provider-{choice.Provider.Id}", PaneRegion.Main,
                new($"{(choice.Enabled ? "Disable" : "Enable")} {choice.Provider.DisplayName}",
                    Handle(() => SaveAsync((user, ct) => user.Providers.SetEnabledAsync(choice.Provider.Id, !choice.Enabled, ct))))
                { Disabled = _saving });
            if (!choice.Enabled || !_features.TryGetValue(choice.Provider.Id, out var features))
                continue;
            foreach (var feature in features)
            {
                yield return new PaneButtonControl($"provider-{choice.Provider.Id}-feature-{feature.Id}", PaneRegion.Main,
                    new($"{(feature.Enabled ? "Disable" : "Enable")} {feature.DisplayName}",
                        Handle(() => SaveAsync((user, ct) => Settings(user, choice.Provider.Id)
                            .SetEnabledAsync(feature.Id, !feature.Enabled, ct)))) { Disabled = _saving });
            }
        }
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            if (User is not { } user)
                return;
            var choices = await user.Providers.ListAsync(Lifetime);
            var features = new Dictionary<string, IReadOnlyList<IntegrationFeatureChoice>>(StringComparer.Ordinal);
            foreach (var choice in choices)
            {
                if (!choice.Enabled || user.Features.GetKeyed<IIntegrationProviderFeatures>(choice.Provider.Id) is not { } settings)
                    continue;
                try
                {
                    features.Add(choice.Provider.Id, await settings.ListAsync(Lifetime));
                }
                catch (ProviderDisabledException)
                {
                    // Another session opted out after the provider choices were read.
                }
            }
            if (version == _loadVersion)
            {
                _choices = choices;
                _features = features;
                _error = null;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not load provider choices ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion)
                _error = "Provider settings are temporarily unavailable.";
        }
        finally
        {
            if (version == _loadVersion)
                _loading = false;
        }
    }

    private static IIntegrationProviderFeatures Settings(ITayOsUser user, string providerId) =>
        user.Features.GetKeyed<IIntegrationProviderFeatures>(providerId)
        ?? throw new InvalidOperationException("This provider no longer supplies feature settings.");

    private async Task SaveAsync(Func<ITayOsUser, CancellationToken, Task> save)
    {
        if (_saving || User is not { } user)
            return;
        _saving = true;
        try
        {
            await save(user, Lifetime);
            await LoadAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (ProviderDisabledException ex)
        {
            await LoadAsync();
            _error = ex.Message;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not save the provider choice ({FailureType}).", ex.GetType().Name);
            _error = "The provider choice could not be saved.";
        }
        finally
        {
            _saving = false;
        }
    }
}
