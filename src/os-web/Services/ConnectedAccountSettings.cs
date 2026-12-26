using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// A configured provider: the provider's OAuth registration and the host's origin, callback path and scheme for it. The
/// registration's scopes are only the sign-in scopes the connect flow itself needs; components add the delegated scopes for
/// their features through <see cref="ConnectedAccountScopeOptions"/>.
/// </summary>
internal sealed record ConnectedAccountRegistration(AccountProviderRegistration Provider, string Origin)
{
    public string ProviderId => Provider.Kind.Id;
    public string Scheme => $"ConnectedAccount-{ProviderId}";
    public string CallbackPath => $"/auth/accounts/{ProviderId}/callback";
    public string CallbackUrl => Origin + CallbackPath;
    public override string ToString() => Provider.Kind.Label;

    public bool MatchesOrigin(HttpRequest request) =>
        request.PathBase == PathString.Empty
        && string.Equals($"{request.Scheme}://{request.Host.Value}", Origin, StringComparison.Ordinal);
}

internal sealed class ConnectedAccountSettings
{
    private const string OriginKey = "TAYOS_CONNECTED_ACCOUNTS_ORIGIN";

    public IReadOnlyList<ConnectedAccountRegistration> Enabled { get; }
    public IReadOnlyList<AccountProviderDefinition> CredentialProviders { get; }
    public IReadOnlyList<string> Diagnostics { get; }
    private readonly Dictionary<string, AccountProviderKind> _kinds;
    private readonly Dictionary<string, string> _integrationLabels;

    public ConnectedAccountSettings(IEnumerable<AccountProviderDefinition> providers, Func<string, string?> read,
        IEnumerable<IntegrationProvider>? integrations = null)
    {
        var definitions = providers.ToArray();
        CredentialProviders = Array.AsReadOnly(definitions.Where(provider => provider.CredentialFields is not null).ToArray());
        _kinds = definitions.ToDictionary(provider => provider.Kind.Id, provider => provider.Kind, StringComparer.Ordinal);
        _integrationLabels = (integrations ?? []).ToDictionary(provider => provider.Id, provider => provider.DisplayName, StringComparer.Ordinal);
        // A blank value (for example an optional Compose pass-through) means the setting isn't configured.
        var source = read;
        read = name => string.IsNullOrWhiteSpace(source(name)) ? null : source(name);
        List<ConnectedAccountRegistration> enabled = [];
        List<string> diagnostics = [];
        var origin = GetOrigin(read(OriginKey));
        foreach (var provider in definitions)
        {
            var configuration = provider.ReadConfiguration(read);
            if (!configuration.IsConfigured)
            {
                continue;
            }

            List<string> invalid = [.. configuration.InvalidSettings];
            if (origin is null)
                invalid.Add(OriginKey);
            if (configuration.Registration is not { } registration || invalid.Count != 0)
            {
                diagnostics.Add($"{configuration.Kind.Label} connections are disabled. Set valid values for {string.Join(", ", invalid)}.");
                continue;
            }

            enabled.Add(new(registration, origin!));
        }

        Enabled = enabled.AsReadOnly();
        Diagnostics = diagnostics.AsReadOnly();
    }

    public ConnectedAccountRegistration? Find(string? provider) =>
        Enabled.SingleOrDefault(registration => registration.ProviderId == provider);

    public AccountProviderKind? Kind(string provider) => _kinds.GetValueOrDefault(provider);

    public string Label(string provider) =>
        Kind(provider)?.Label ?? _integrationLabels.GetValueOrDefault(provider) ?? provider;

    private static string? GetOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host)
        && (value == uri.GetLeftPart(UriPartial.Authority) || value == uri.GetLeftPart(UriPartial.Authority) + "/")
        && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority) : null;
}
