using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;

namespace TayOs.Components.Panes.Providers;

public sealed class ProvidersSection : SettingsSectionView<ProvidersTab>
{
    public override string Id => SettingsPaneView.ProvidersSection;
    public override string Title => "Providers";
    public override string Summary => "Set up the services Taylor OS can use";
    public override string Icon => "◈";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
}

public sealed class ProvidersTab : ControlPane
{
    internal const string NotConfigured = "Not configured on this server. An administrator needs to add its key.";

    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<ProvidersTab> Logger { get; set; } = default!;
    [Inject] private IEnumerable<IProviderGroup> Groups { get; set; } = default!;
    [Inject] private IEnumerable<ISettingsSection> Sections { get; set; } = default!;
    [Inject] private IHostEnvironment Environment { get; set; } = default!;

    private IReadOnlyList<IntegrationProviderChoice> _choices = [];
    private IReadOnlyDictionary<string, IReadOnlyList<IntegrationFeatureChoice>> _features =
        new Dictionary<string, IReadOnlyList<IntegrationFeatureChoice>>();
    private bool _loading = true;
    private bool _saving;
    private string? _error;
    private string? _justEnabled;
    private int _loadVersion;

    protected override Task OnInitializedAsync()
    {
        Watch([IUserProviders.Changed, IIntegrationProviderFeatures.Changed], LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("provider-choice-help", PaneRegion.Intro,
            "Set up a provider by adding what it uses, such as an account, a feed or a place, in its section. " +
            "Providers do nothing for you until then, and setting one up doesn't grant access or supply credentials.");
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

        var groups = Groups.ToArray();
        var claimed = _choices.Where(choice => !choice.Provider.DevelopmentOnly)
            .ToLookup(choice => groups.FirstOrDefault(group => group.Claims(choice.Provider)));
        var nested = Sections.Where(section => section.Id != SettingsPaneView.ProvidersSection)
            .ToLookup(section => SettingsSections.NestedIn(section, groups));
        foreach (var group in groups)
        {
            var anchor = SettingsPaneView.ProviderGroupAnchor(group.Id);
            if (GroupControl(anchor, group.Title, group.Description, claimed[group], group.NextStep,
                    [.. nested[group].Select(section => new ProviderGroupLink(section.Id, section.Title, section.Icon, section.Summary,
                        SettingsPaneView.SectionHref(section.Id)))], anchor, group) is { } control)
                yield return control;
        }
        if (GroupControl("provider-other", "Other providers", null, claimed[null]) is { } other)
            yield return other;
        if (Environment.IsDevelopment() &&
            GroupControl("provider-development", "Development samples", "Try sample data without connecting real accounts.",
                _choices.Where(choice => choice.Provider.DevelopmentOnly)) is { } samples)
            yield return samples;
    }

    private PaneControl? GroupControl(string id, string title, string? description,
        IEnumerable<IntegrationProviderChoice> choices, PaneButton? nextStep = null,
        IReadOnlyList<ProviderGroupLink>? links = null, string? anchor = null,
        IProviderGroup? group = null)
    {
        var rows = new List<ProviderGroupRow>();
        string? confirmation = null;
        foreach (var choice in choices)
        {
            var provider = choice.Provider;
            if (choice.Enabled && provider.RequiresSetup && _justEnabled == provider.Id)
                confirmation = $"{provider.DisplayName} is set up.";
            ProviderToggle[] features = choice.Enabled && _features.TryGetValue(provider.Id, out var settings)
                ? [.. settings.Select(feature => new ProviderToggle(feature.Id, feature.DisplayName, feature.Enabled,
                    Handle(() => SaveAsync((user, ct) => Settings(user, provider.Id)
                        .SetEnabledAsync(feature.Id, !feature.Enabled, ct))))
                    { ResumeRequired = feature.ResumeRequired })]
                : [];
            rows.Add(new(provider.Id, provider.DisplayName, provider.Description, features)
            {
                SetUp = choice.Enabled,
                Configure = choice.Configured ? group?.Configure(provider) : null,
                SetupNotice = choice.Configured ? group?.SetupNotice(provider) : NotConfigured,
                Setup = choice.Configured && provider.RequiresSetup && group?.ManagesSetup(provider) != true
                    ? new(choice.Enabled ? $"Remove {provider.DisplayName}" : $"Set up {provider.DisplayName}",
                        Handle(() => SaveAsync((user, ct) => user.Providers.SetEnabledAsync(provider.Id, !choice.Enabled, ct),
                            enabledProvider: choice.Enabled ? null : provider.Id)))
                    {
                        Kind = choice.Enabled ? PaneActionKind.Secondary : PaneActionKind.Primary,
                        Busy = _saving
                    }
                    : null
            });
        }
        links ??= [];
        return rows.Count == 0 && links.Count == 0 ? null : PaneControl.For<ProviderGroupControl, ProviderGroupModel>(id, PaneRegion.Main,
            new(title, description, rows, _saving, nextStep, confirmation) { Links = links, Anchor = anchor });
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            if (User is not { } user)
                return;
            var choices = (await user.Providers.ListAsync(Lifetime))
                .Where(choice => !choice.Provider.DevelopmentOnly || Environment.IsDevelopment()).ToArray();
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
                    // Another session removed the provider's setup after the provider choices were read.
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

    private async Task SaveAsync(Func<ITayOsUser, CancellationToken, Task> save, string? enabledProvider = null)
    {
        if (_saving || User is not { } user)
            return;
        _saving = true;
        _justEnabled = null;
        try
        {
            await save(user, Lifetime);
            _justEnabled = enabledProvider;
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
