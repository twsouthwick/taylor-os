using System.Globalization;
using TayOs.Accounts;
using TayOs.Tasks;

namespace TayOs.Provider.GitHub;

/// <summary>
/// GitHub.com accounts connected with a classic personal access token, for owners who don't register an OAuth app. The token's
/// scopes must cover each selected access area, and its expiry drives the key countdown. Fine-grained tokens are refused
/// because GitHub doesn't let them read notifications.
/// </summary>
internal sealed class GitHubPatAccountProvider : ICredentialAccountProvider
{
    internal const string ProviderId = "github-pat";
    internal const string TokenField = "token";
    internal const string ScopesHeader = "X-OAuth-Scopes";
    internal const string ExpirationHeader = "github-authentication-token-expiration";
    private const string FineGrainedPrefix = "github_pat_";
    private const string ClassicPrefix = "ghp_";

    internal const string FineGrainedRefusal =
        "This is a fine-grained personal access token. GitHub doesn't allow fine-grained tokens to read notifications, " +
        "so create a classic personal access token instead.";
    internal const string RejectedRefusal =
        "GitHub rejected this token. Check that it's a current classic personal access token, then try again.";
    internal const string ExpiryRefusal =
        "GitHub reported an expiry date for this token that Taylor OS couldn't read. Create a new classic token and try again.";

    internal static readonly AccountProviderKind ProviderKind = new(ProviderId, "GitHub (personal access token)")
    {
        Service = "GitHub",
        AccountTypeHint = "Connect a GitHub.com account with a classic personal access token.",
    };

    internal static readonly AccountCredentialField[] Fields =
    [
        new(TokenField, "Classic personal access token", AccountCredentialFieldKind.Secret)
        {
            Help = "Create a classic token under GitHub Settings > Developer settings > Personal access tokens > Tokens (classic). " +
                "Select read:user for activity, notifications for notifications, and repo only if you want private repositories. " +
                "Fine-grained tokens can't read notifications.",
        },
    ];

    // Each area and the token scopes that cover it; GitHub's broader scopes include the narrower ones.
    private static readonly (string Access, string Scope, string[] CoveredBy)[] Requirements =
    [
        (GitHubAccountProvider.ActivityAccessId, GitHubAccountProvider.ActivityScope, ["read:user", "user"]),
        (NotificationsAccountAccess.ReadId, GitHubAccountProvider.NotificationsScope, ["notifications", "repo"]),
        (GitHubAccountProvider.PrivateRepositoriesAccessId, GitHubAccountProvider.PrivateRepositoriesScope, ["repo"]),
        (TasksAccountAccess.ReadId, GitHubAccountProvider.ActivityScope, ["read:user", "user"]),
    ];

    private static readonly ConnectedAccountAccess SupportedAccess = new(Requirements.Select(requirement => requirement.Access));

    public AccountProviderKind Kind => ProviderKind;

    public bool UsesKey => true;

    public string? RefuseInput(IReadOnlyDictionary<string, string> fields) =>
        fields.TryGetValue(TokenField, out var token) && token.Trim().StartsWith(FineGrainedPrefix, StringComparison.Ordinal)
            ? FineGrainedRefusal : null;

    public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) =>
        fields.TryGetValue(TokenField, out var value) && value.Trim() is var token && IsClassicToken(token)
            ? new(GitHubApi.BaseAddress, $"Bearer {token}")
            : null;

    /// <summary>A current <c>ghp_</c> token or a legacy 40-character hexadecimal token. Nothing else is sent to GitHub.</summary>
    internal static bool IsClassicToken(string token) =>
        token.StartsWith(ClassicPrefix, StringComparison.Ordinal)
            ? token.Length == ClassicPrefix.Length + 36 && token.Skip(ClassicPrefix.Length).All(char.IsAsciiLetterOrDigit)
            : token.Length == 40 && token.All(char.IsAsciiHexDigit);

    public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
        await CheckAsync(client, access, ct) is CredentialVerification.Accepted accepted ? accepted.Profile : null;

    public async Task<CredentialVerification?> CheckAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
    {
        if (access.IsEmpty || !SupportedAccess.Contains(access))
        {
            return null;
        }

        HttpResponseMessage response;
        try
        {
            using var request = GitHubApi.CreateRequest(new(GitHubApi.BaseAddress, "user"), accessToken: null);
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            return new CredentialVerification.Refused(RejectedRefusal);
        }

        using (response)
        {
            try
            {
                await GitHubApi.ThrowIfFailedAsync(response, ct);
            }
            catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
            {
                return new CredentialVerification.Refused(RejectedRefusal);
            }

            // Only classic tokens and OAuth tokens report their scopes; a fine-grained token reaches here only if it wasn't
            // recognized by its prefix.
            if (!response.Headers.TryGetValues(ScopesHeader, out var scopeValues))
            {
                return new CredentialVerification.Refused(FineGrainedRefusal);
            }
            if (Missing(ReadScopes(scopeValues), access) is { Count: > 0 } missing)
            {
                return new CredentialVerification.Refused(DescribeMissing(missing));
            }
            if (!TryReadExpiry(response, out var expiresAt))
            {
                return new CredentialVerification.Refused(ExpiryRefusal);
            }

            using var user = await GitHubApi.ReadJsonAsync(response, ct);
            return user is not null && GitHubAccountProvider.ReadUser(user.RootElement) is { } profile
                ? new CredentialVerification.Accepted(profile, expiresAt)
                : null;
        }
    }

    internal static HashSet<string> ReadScopes(IEnumerable<string> values) =>
        values.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The scopes, in area order, that the token needs for <paramref name="access"/> but lacks.</summary>
    internal static List<string> Missing(IReadOnlySet<string> scopes, ConnectedAccountAccess access) =>
        Requirements.Where(requirement => access.Contains(requirement.Access) && !requirement.CoveredBy.Any(scopes.Contains))
            .Select(requirement => requirement.Scope)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    internal static string DescribeMissing(IReadOnlyList<string> missing) => missing.Count == 1
        ? $"This token is missing the {missing[0]} scope. Add it to the token on GitHub, or clear that access, then try again."
        : $"This token is missing the {string.Join(", ", missing.SkipLast(1))} and {missing[^1]} scopes. " +
            "Add them to the token on GitHub, or clear that access, then try again.";

    /// <summary>
    /// Reads GitHub's expiry header, such as <c>2026-03-14 15:00:00 UTC</c> or <c>2026-03-14 15:00:00 -0700</c>. A missing
    /// header means the token doesn't expire; a malformed one fails.
    /// </summary>
    internal static bool TryReadExpiry(HttpResponseMessage response, out DateTimeOffset? expiresAt)
    {
        expiresAt = null;
        if (!response.Headers.TryGetValues(ExpirationHeader, out var values))
        {
            return true;
        }
        if (values.ToArray() is not [var value])
        {
            return false;
        }

        value = value.Trim();
        if (value.EndsWith(" UTC", StringComparison.Ordinal))
        {
            value = value[..^4] + " +00:00";
        }
        else if (value.Length > 5 && value[^5] is '+' or '-' && value[^4..].All(char.IsAsciiDigit))
        {
            value = value.Insert(value.Length - 2, ":");
        }
        if (!DateTimeOffset.TryParseExact(value, "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var parsed))
        {
            return false;
        }
        expiresAt = parsed.ToUniversalTime();
        return true;
    }
}
