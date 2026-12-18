namespace TayOs.Services;

internal sealed record ConnectedAccountRegistration(
    string Provider, string Label, string Origin, string ClientId, string ClientSecret,
    string AuthorizationEndpoint, string TokenEndpoint, string UserInfoEndpoint,
    string[] Scopes, string[] RequiredScopes, string[]? CleanupScopes = null, string[]? CalendarScopes = null)
{
    /// <summary>The extra scopes requested only when the owner explicitly enables cleanup for a connection.</summary>
    public string[] CleanupScopeList => CleanupScopes ?? [];

    /// <summary>
    /// The scopes that let Taylor OS read calendars. They are part of <see cref="Scopes"/>, so every connect and
    /// reconnect asks for mail and calendar together. A grant without them still connects mail, and Accounts offers a
    /// reconnect to enable calendar.
    /// </summary>
    public string[] CalendarScopeList => CalendarScopes ?? [];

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
            enabled.Add(new(Graph, "Outlook", origin!, graphClientId.ToString("D"), secret!,
                endpoint + "/authorize", endpoint + "/token", "https://graph.microsoft.com/oidc/userinfo",
                ["openid", "profile", "email", "offline_access", "Mail.Read", "Calendars.ReadWrite"],
                ["Mail.Read"],
                // Moving mail needs Mail.ReadWrite; Taylor OS never sends (Mail.Send) or permanently deletes with it.
                ["Mail.ReadWrite"],
                ["Calendars.ReadWrite"]));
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

            const string gmailRead = "https://www.googleapis.com/auth/gmail.readonly";
            enabled.Add(new(Google, "Gmail", origin!, clientId!, secret!,
                "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
                "https://openidconnect.googleapis.com/v1/userinfo",
                ["openid", "profile", "email", gmailRead], [gmailRead],
                // gmail.modify changes labels and moves mail to Trash; it can't send or permanently delete.
                ["https://www.googleapis.com/auth/gmail.modify"]));
        }
    }

    public ConnectedAccountRegistration? Find(string? provider) =>
        Enabled.SingleOrDefault(registration => registration.Provider == provider);

    public static string Label(string provider) => provider switch
    {
        Graph => "Outlook",
        Google => "Gmail",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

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
