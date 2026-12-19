namespace TayOs.Services;

/// <summary>
/// A configured provider. <see cref="Scopes"/> are only the sign-in scopes the connect flow itself needs; components add
/// the delegated scopes for their features through <see cref="ConnectedAccountScopeOptions"/>.
/// </summary>
internal sealed record ConnectedAccountRegistration(
    string Provider, string Label, string Origin, string ClientId, string ClientSecret,
    string AuthorizationEndpoint, string TokenEndpoint, string UserInfoEndpoint, string[] Scopes)
{
    public string Scheme => $"ConnectedAccount-{Provider}";
    public string CallbackPath => $"/auth/accounts/{Provider}/callback";
    public string CallbackUrl => Origin + CallbackPath;
    public override string ToString() => Label;

    public bool MatchesOrigin(HttpRequest request) =>
        request.PathBase == PathString.Empty
        && string.Equals($"{request.Scheme}://{request.Host.Value}", Origin, StringComparison.Ordinal);
}

internal sealed class ConnectedAccountSettings
{
    internal const string Graph = ConnectedAccountProviders.Graph;
    internal const string Google = ConnectedAccountProviders.Google;
    private const string EntraHost = "https://login.microsoftonline.com";
    private const string OriginKey = "TAYOS_CONNECTED_ACCOUNTS_ORIGIN";

    public IReadOnlyList<ConnectedAccountRegistration> Enabled { get; }
    public IReadOnlyList<string> Diagnostics { get; }

    public ConnectedAccountSettings(Func<string, string?> read)
    {
        // A blank value (for example an optional Compose pass-through) means the setting isn't configured.
        var source = read;
        read = name => string.IsNullOrWhiteSpace(source(name)) ? null : source(name);
        List<ConnectedAccountRegistration> enabled = [];
        List<string> diagnostics = [];
        var origin = GetOrigin(read(OriginKey));
        AddGraph();
        AddGoogle();
        Enabled = enabled.AsReadOnly();
        Diagnostics = diagnostics.AsReadOnly();

        void AddGraph()
        {
            var clientId = read("GRAPH_CLIENT_ID");
            var secret = read("GRAPH_CLIENT_SECRET");
            var tenant = read("GRAPH_TENANT_ID");
            var authority = read("GRAPH_AUTHORITY");
            if (clientId is null && secret is null && tenant is null && authority is null)
            {
                return;
            }

            var tenantFromAuthority = authority?.StartsWith(EntraHost + "/", StringComparison.Ordinal) == true
                ? authority[(EntraHost.Length + 1)..].TrimEnd('/')
                : null;
            var tenantId = NormalizeTenant(tenant ?? tenantFromAuthority);
            List<string> invalid = [];
            if (!Guid.TryParseExact(clientId, "D", out var graphClientId) || graphClientId == Guid.Empty)
                invalid.Add("GRAPH_CLIENT_ID");
            if (!IsCredential(secret))
                invalid.Add("GRAPH_CLIENT_SECRET");
            if (tenantId is null || (authority is not null && NormalizeTenant(tenantFromAuthority) != tenantId))
                invalid.Add("GRAPH_TENANT_ID or GRAPH_AUTHORITY");
            if (origin is null)
                invalid.Add(OriginKey);
            if (invalid.Count != 0)
            {
                diagnostics.Add($"Outlook connections are disabled. Set valid values for {string.Join(", ", invalid)}.");
                return;
            }

            var endpoint = $"{EntraHost}/{tenantId}/oauth2/v2.0";
            enabled.Add(new(Graph, GraphAccountProvider.ProviderKind.Label, origin!, graphClientId.ToString("D"), secret!,
                endpoint + "/authorize", endpoint + "/token", "https://graph.microsoft.com/oidc/userinfo",
                [.. GraphAccountProvider.Scopes]));
        }

        void AddGoogle()
        {
            var clientId = read("GOOGLE_CLIENT_ID");
            var secret = read("GOOGLE_CLIENT_SECRET");
            if (clientId is null && secret is null)
            {
                return;
            }

            List<string> invalid = [];
            if (!IsCredential(clientId) || !clientId!.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal))
                invalid.Add("GOOGLE_CLIENT_ID");
            if (!IsCredential(secret))
                invalid.Add("GOOGLE_CLIENT_SECRET");
            if (origin is null)
                invalid.Add(OriginKey);
            if (invalid.Count != 0)
            {
                diagnostics.Add($"Gmail connections are disabled. Set valid values for {string.Join(", ", invalid)}.");
                return;
            }

            enabled.Add(new(Google, GoogleAccountProvider.ProviderKind.Label, origin!, clientId!, secret!,
                "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
                "https://openidconnect.googleapis.com/v1/userinfo",
                [.. GoogleAccountProvider.Scopes]));
        }
    }

    public ConnectedAccountRegistration? Find(string? provider) =>
        Enabled.SingleOrDefault(registration => registration.Provider == provider);

    public static string Label(string provider) =>
        AccountProviderKinds.Find(provider)?.Label ?? throw new ArgumentOutOfRangeException(nameof(provider));

    private static bool IsCredential(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(c => c is > ' ' and <= '~');

    private static string? NormalizeTenant(string? value) => value switch
    {
        "common" or "organizations" or "consumers" => value,
        _ => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id.ToString("D") : null
    };

    private static string? GetOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host)
        && (value == uri.GetLeftPart(UriPartial.Authority) || value == uri.GetLeftPart(UriPartial.Authority) + "/")
        && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority) : null;
}
