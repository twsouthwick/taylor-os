using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>
/// A keyed provider's host-level API key, shared by every owner. It's read once from the
/// <see cref="ConfigurationKey"/> setting, which the AppHost supplies from a secret parameter. There are no per-owner keys.
/// Resolve it as a keyed service with the provider's ID.
/// </summary>
public sealed class ProviderHostKey(string providerId, string? value)
{
    /// <summary>The configuration key for <paramref name="providerId"/>'s API key, <c>Providers:{id}:ApiKey</c>.</summary>
    public static string ConfigurationKey(string providerId) => $"Providers:{providerId}:ApiKey";

    public string ProviderId => providerId;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(value);

    /// <summary>The configured key, or false when the server has none. A provider without a key makes no requests.</summary>
    public bool TryGet([NotNullWhen(true)] out string? key)
    {
        key = IsConfigured ? value!.Trim() : null;
        return key is not null;
    }

    public override string ToString() => $"{nameof(ProviderHostKey)}({providerId}, {(IsConfigured ? "configured" : "not configured")})";
}

public static class ProviderHostKeyExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers <paramref name="provider"/> as a provider that needs a host-level API key, and its
        /// <see cref="ProviderHostKey"/> as a keyed singleton under the provider ID. Without a key the provider is listed as not
        /// configured and stays off for every owner, so the opt-in checks it already makes keep it from sending requests.
        /// </summary>
        public ITayOsBuilder AddKeyedIntegrationProvider(IntegrationProvider provider)
        {
            tayOs.AddIntegrationProvider(provider);
            var services = tayOs.Builder.Services;
            if (services.Any(service => service.IsKeyedService && service.ServiceType == typeof(ProviderHostKey)
                && Equals(service.ServiceKey, provider.Id)))
                return tayOs;

            var key = new ProviderHostKey(provider.Id, tayOs.Builder.Configuration[ProviderHostKey.ConfigurationKey(provider.Id)]);
            services.TryAddKeyedSingleton(provider.Id, key);
            services.AddSingleton(new IntegrationProviderHostSetting(provider.Id, key.IsConfigured));
            return tayOs;
        }
    }
}
