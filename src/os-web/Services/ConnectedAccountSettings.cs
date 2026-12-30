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
    private static readonly HashSet<string> ReservedProfileHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Cookie2", "Set-Cookie", "Api-Key", "X-Api-Key", "X-Access-Token", "X-Auth-Token",
        "Host", "Connection", "Keep-Alive", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Expect",
        "Forwarded", "Via", "Referer", "Origin", "Range", "Accept-Encoding", "X-Real-IP",
        "X-Rewrite-URL", "X-HTTP-Method", "X-HTTP-Method-Override", "X-Method-Override",
    };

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

            if (configuration.Registration is { } configured)
                ValidateProfile(configured);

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

    private static void ValidateProfile(AccountProviderRegistration registration)
    {
        var profile = registration.Profile;
        if (profile is null)
        {
            if (!Uri.TryCreate(registration.UserInfoEndpoint, UriKind.Absolute, out var endpoint) || !IsProfileEndpoint(endpoint))
                throw new InvalidOperationException($"The OAuth user info endpoint for {registration.Kind.Id} must be absolute HTTPS.");
            return;
        }

        if (profile.Read is null || (profile.Endpoint is { } address ? !IsProfileEndpoint(address) : profile.Headers.Count != 0))
            throw new InvalidOperationException($"Invalid OAuth profile configuration for {registration.Kind.Id}.");

        using var request = new HttpRequestMessage();
        foreach (var (name, value) in profile.Headers)
        {
            if (ReservedProfileHeaders.Contains(name) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Reserved OAuth profile request header for {registration.Kind.Id}.");
            try
            {
                request.Headers.Add(name, value);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
            {
                throw new InvalidOperationException($"Invalid OAuth profile request header for {registration.Kind.Id}.");
            }
        }
    }

    private static bool IsProfileEndpoint(Uri endpoint) =>
        endpoint.IsAbsoluteUri && endpoint.Scheme == Uri.UriSchemeHttps && endpoint.Host.Length != 0
        && endpoint.UserInfo.Length == 0 && endpoint.Fragment.Length == 0;

    private static string? GetOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host)
        && (value == uri.GetLeftPart(UriPartial.Authority) || value == uri.GetLeftPart(UriPartial.Authority) + "/")
        && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority) : null;
}
