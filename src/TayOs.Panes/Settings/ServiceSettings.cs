using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;

namespace TayOs.Components.Panes.Settings;

internal sealed class ServiceSettings : ControlPane
{
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<ServiceSettings> Logger { get; set; } = default!;

    private IntegrationProviderChoice? _choice;
    private IReadOnlyList<IntegrationFeatureChoice> _features = [];
    private bool _loading = true;
    private bool _saving;
    private string? _error;
    private string? _confirmation;
    private int _version;

    private string ProviderId => ConnectionDetailSelection!.ItemId!;

    protected override Task OnInitializedAsync()
    {
        Watch([IUserProviders.Changed, IIntegrationProviderFeatures.Changed], LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls() => DescribeConnectionControls(ConnectionDetailSelection!);

    protected override IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection)
    {
        if (_error is { } error)
            yield return new PaneStateControl("service-error", PaneRegion.Detail, PaneStateKind.Error, error,
                new("Try again", Handle(LoadAsync)));
        if (_loading)
        {
            yield return new PaneStateControl("service-loading", PaneRegion.Detail, PaneStateKind.Loading, "Loading service settings…");
            yield break;
        }
        if (_choice is not { } choice)
            yield break;

        var provider = choice.Provider;
        yield return new PaneTextControl("service-description", PaneRegion.Detail, provider.Description);
        if (!choice.Configured)
        {
            yield return new PaneStateControl("service-unconfigured", PaneRegion.Detail, PaneStateKind.Notice,
                "Not configured on this server. An administrator needs to add its key.");
            yield break;
        }
        if (provider.RequiresSetup)
            yield return Switch("service-enabled", new(provider.DisplayName, choice.Enabled,
                Handle(() => SaveAsync((user, ct) => user.Providers.SetEnabledAsync(provider.Id, !choice.Enabled, ct),
                    choice.Enabled ? null : $"{provider.DisplayName} is set up.")), _saving));
        foreach (var feature in _features)
        {
            var change = Handle(() => SaveAsync((user, ct) => Settings(user)
                .SetEnabledAsync(feature.Id, !feature.Enabled, ct)));
            if (feature.ResumeRequired)
                yield return new PaneButtonControl($"feature-{feature.Id}", PaneRegion.Detail,
                    new($"Resume {feature.DisplayName}", change) { Disabled = _saving });
            else
                yield return Switch($"feature-{feature.Id}", new(feature.DisplayName, feature.Enabled, change, _saving));
        }
        if (_confirmation is { } confirmation && choice.Enabled)
            yield return new PaneStateControl("service-confirmation", PaneRegion.Detail, PaneStateKind.Notice, confirmation);
    }

    private static PaneControl Switch(string id, ServiceSwitch.Data toggle) =>
        PaneControl.For<ServiceSwitch, ServiceSwitch.Data>(id, PaneRegion.Detail, toggle);

    private async Task LoadAsync()
    {
        var version = ++_version;
        try
        {
            if (User is not { } user)
                return;
            var choice = (await user.Providers.ListAsync(Lifetime)).FirstOrDefault(choice => choice.Provider.Id == ProviderId);
            IReadOnlyList<IntegrationFeatureChoice> features = [];
            if (choice is { Enabled: true, Configured: true } &&
                user.Features.GetKeyed<IIntegrationProviderFeatures>(ProviderId) is { } settings)
            {
                try
                {
                    features = await settings.ListAsync(Lifetime);
                }
                catch (ProviderDisabledException)
                {
                    // Another session switched off the provider between the two reads.
                    choice = choice with { Enabled = false };
                }
            }
            if (version == _version && !Lifetime.IsCancellationRequested)
            {
                _choice = choice;
                _features = features;
                _error = null;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not load service settings ({FailureType}).", ex.GetType().Name);
            if (version == _version)
                _error = "Service settings are temporarily unavailable.";
        }
        finally
        {
            if (version == _version)
                _loading = false;
        }
    }

    private IIntegrationProviderFeatures Settings(ITayOsUser user) =>
        user.Features.GetKeyed<IIntegrationProviderFeatures>(ProviderId)
        ?? throw new InvalidOperationException("This provider no longer supplies feature settings.");

    private async Task SaveAsync(Func<ITayOsUser, CancellationToken, Task> save, string? confirmation = null)
    {
        if (_saving || User is not { } user)
            return;
        _saving = true;
        _confirmation = null;
        try
        {
            await save(user, Lifetime);
            _confirmation = confirmation;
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
            Logger.LogWarning("Could not save the service choice ({FailureType}).", ex.GetType().Name);
            _error = "The service choice could not be saved.";
        }
        finally
        {
            _saving = false;
        }
    }
}
