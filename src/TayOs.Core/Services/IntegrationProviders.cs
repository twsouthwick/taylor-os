using TayOs.Models;

namespace TayOs.Services;

/// <summary>Discoverable metadata, not a provider instance or a grant.</summary>
public sealed record IntegrationProvider(string Id, string DisplayName)
{
    public string Description { get; init; } = "";

    /// <summary>Feature and capability types supplied by the provider; not proof of consent or server availability.</summary>
    public IReadOnlyList<Type> Capabilities { get; init; } = [];

    public bool DevelopmentOnly { get; init; }

    /// <summary>Capabilities this provider supplies for adding a source, not proof of the owner's consent.</summary>
    public IReadOnlyList<Type> SetupCapabilities { get; init; } = [];

    /// <summary>
    /// Whether the owner must set the provider up in Settings before it runs. Leave it off for providers that act only on
    /// what the owner configures (accounts, followed sources, saved places or cameras): adding one is the setup. Turn it on
    /// for providers with nothing of their own to configure, such as AI services that would otherwise read owner data.
    /// </summary>
    public bool RequiresSetup { get; init; }
}

/// <summary>
/// A registered provider and whether it's available to the owner. <see cref="Configured"/> is false while the server lacks a
/// host-level setting the provider needs, such as its API key; such a provider is never enabled.
/// </summary>
public sealed record IntegrationProviderChoice(IntegrationProvider Provider, bool Enabled)
{
    public bool Configured { get; init; } = true;

    /// <summary>Whether the owner has opted into the service at least once.</summary>
    public bool PreviouslyEnabled { get; init; }
}

/// <summary>
/// Whether the server has the host-level setting, such as an API key, that the provider with <paramref name="ProviderId"/>
/// needs before it runs. An unconfigured provider is listed as not configured and stays off for every owner.
/// </summary>
public sealed record IntegrationProviderHostSetting(string ProviderId, bool Configured);

public sealed record IntegrationFeatureChoice(string Id, string DisplayName, bool Enabled)
{
    public bool ResumeRequired { get; init; }
}

/// <summary>Optional settings supplied by an integration provider as a user feature keyed by provider ID.</summary>
public interface IIntegrationProviderFeatures
{
    static ChangeTopic Changed { get; } = new("integration-provider-features");

    Task<IReadOnlyList<IntegrationFeatureChoice>> ListAsync(CancellationToken ct);
    Task SetEnabledAsync(string featureId, bool enabled, CancellationToken ct);
}

/// <summary>
/// One owner's view of the registered integration providers. A provider is available as soon as it is registered and works
/// on whatever the owner configures for it; only <see cref="IntegrationProvider.RequiresSetup"/> providers stay off until
/// the owner sets them up.
/// </summary>
public interface IUserProviders
{
    static ChangeTopic Changed { get; } = new("integration-providers");

    Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct);
    Task<bool> IsEnabledAsync(string providerId, CancellationToken ct);
    Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct);
}

public sealed class ProviderDisabledException(string providerName)
    : Exception($"{providerName} isn't available. Check its setup in Settings under Connections before trying again.")
{
    public string ProviderName { get; } = providerName;
}

public static class UserProviderExtensions
{
    extension(ITayOsUser user)
    {
        public IUserProviders Providers => user.Features.Get<IUserProviders>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with its provider policy.");
    }

    extension(IUserProviders providers)
    {
        /// <summary>Checks that the provider is available to the current owner immediately before provider dispatch.</summary>
        public async Task RequireEnabledAsync(IntegrationProvider provider, CancellationToken ct)
        {
            if (!await providers.IsEnabledAsync(provider.Id, ct))
                throw new ProviderDisabledException(provider.DisplayName);
        }
    }
}
