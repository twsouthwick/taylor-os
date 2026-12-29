using Microsoft.Extensions.Configuration;

namespace TayOs.AppHost;

/// <summary>
/// Supplies keyed providers' host-level API keys. Each configured <c>&lt;provider-id&gt;-api-key</c> parameter becomes a
/// secret parameter forwarded as <c>Providers__&lt;provider-id&gt;__ApiKey</c>, which the provider reads with
/// <c>AddKeyedIntegrationProvider</c>. A provider without one is listed as not configured.
/// </summary>
internal static class ProviderHostKeyParameters
{
    internal const string Suffix = "-api-key";

    /// <summary>The configured key parameters, as (parameter name, provider ID) pairs.</summary>
    internal static IEnumerable<(string Parameter, string ProviderId)> Configured(IConfiguration configuration) =>
        configuration.GetSection("Parameters").GetChildren()
            .Where(parameter => !string.IsNullOrWhiteSpace(parameter.Value))
            .Select(parameter => (parameter.Key, ProviderId(parameter.Key)))
            .Where(entry => entry.Item2 is not null)
            .Select(entry => (entry.Key, entry.Item2!));

    /// <summary>The provider ID a <c>&lt;id&gt;-api-key</c> parameter names, or null when it isn't one.</summary>
    internal static string? ProviderId(string parameter)
    {
        if (!parameter.EndsWith(Suffix, StringComparison.Ordinal))
            return null;
        var id = parameter[..^Suffix.Length];
        return id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;
    }

    internal static string EnvironmentVariable(string providerId) => $"Providers__{providerId}__ApiKey";
}
