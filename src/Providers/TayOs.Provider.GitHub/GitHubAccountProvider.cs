using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Tasks;

namespace TayOs.Provider.GitHub;

/// <summary>GitHub.com accounts connected through an OAuth app with expiring tokens.</summary>
internal sealed class GitHubAccountProvider : IAccountProvider
{
    internal const string ProviderId = "github";
    internal const string ActivityAccessId = "github.activity";
    internal const string PrivateRepositoriesAccessId = "github.private-repos";
    internal const string ActivityScope = "read:user";
    internal const string NotificationsScope = "notifications";
    internal const string PrivateRepositoriesScope = "repo";

    internal static readonly AccountProviderKind ProviderKind = new(ProviderId, "GitHub")
    {
        Service = "GitHub",
        AccountTypeHint = "GitHub.com account",
    };

    internal static readonly AccountAccessDefinition Activity = new(ActivityAccessId, "GitHub activity",
        "See your GitHub profile and public activity.");

    internal static readonly AccountAccessDefinition Notifications = new(NotificationsAccountAccess.ReadId, "Notifications",
        "Read your notifications. Taylor OS doesn't mark them read or change your subscriptions.");

    internal static readonly AccountAccessDefinition PrivateRepositories = new(PrivateRepositoriesAccessId, "Private repositories",
        "Include private repositories. GitHub grants read and write access to all your repositories for this; Taylor OS only reads.")
    {
        SelectedByDefault = false,
    };

    // offline_access opts each sign-in into an expiring access token with a refresh token, even if the app isn't
    // configured for expiring tokens. GitHub doesn't report it as a granted scope.
    private static readonly string[] Scopes = ["offline_access"];

    internal static readonly OAuthAccountProfile Profile = new(ReadProfile)
    {
        Endpoint = new(GitHubApi.BaseAddress, "user"),
        Headers = new Dictionary<string, string>
        {
            ["Accept"] = GitHubApi.MediaType,
            [GitHubApi.VersionHeader] = GitHubApi.Version,
        },
    };

    public AccountProviderKind Kind => ProviderKind;

    /// <summary>Reads the <c>GITHUB_*</c> settings. Not configured when neither is set.</summary>
    public static AccountProviderConfiguration ReadConfiguration(Func<string, string?> read)
    {
        var clientId = read("GITHUB_CLIENT_ID");
        var secret = read("GITHUB_CLIENT_SECRET");
        if (clientId is null && secret is null)
        {
            return AccountProviderConfiguration.NotConfigured(ProviderKind);
        }

        List<string> invalid = [];
        // GitHub App client IDs start with Iv; their user tokens can't read notifications, so only OAuth apps are accepted.
        if (!IsCredential(clientId) || clientId!.StartsWith("Iv", StringComparison.Ordinal))
            invalid.Add("GITHUB_CLIENT_ID");
        if (!IsCredential(secret))
            invalid.Add("GITHUB_CLIENT_SECRET");
        if (invalid.Count != 0)
        {
            return AccountProviderConfiguration.Invalid(ProviderKind, invalid);
        }

        return AccountProviderConfiguration.Valid(new(ProviderKind, clientId!, secret!,
            "https://github.com/login/oauth/authorize", "https://github.com/login/oauth/access_token",
            "", Scopes, new Dictionary<string, string>())
        {
            Profile = Profile,
            GrantedScopeDelimiter = ',',
            PermissionsUrl = "https://github.com/settings/applications",
        });
    }

    /// <summary>Maps <c>GET /user</c> to the durable numeric user ID, shown by name or, failing that, login.</summary>
    internal static ProviderAccount? ReadProfile(JsonElement token, JsonElement? profile) =>
        profile is { } user ? ReadUser(user) : null;

    /// <summary>Maps a <c>GET /user</c> body to the durable numeric user ID, shown by name or, failing that, login.</summary>
    internal static ProviderAccount? ReadUser(JsonElement user)
    {
        if (user.ValueKind != JsonValueKind.Object
            || !user.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
            || !id.TryGetInt64(out var number) || number <= 0)
        {
            return null;
        }

        var name = ProviderResponses.ReadString(user, "name");
        var login = ProviderResponses.ReadString(user, "login");
        var display = !string.IsNullOrWhiteSpace(name) ? name : login;
        return new ProviderAccount(number.ToString(CultureInfo.InvariantCulture), display ?? "GitHub account");
    }

    private static bool IsCredential(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(c => c is > ' ' and <= '~');
}

/// <summary>
/// Binds the GitHub API client and task reader to GitHub accounts connected with OAuth or a personal access token, and
/// stands aside for every other account. Both kinds bind the same features.
/// </summary>
internal sealed class GitHubAccountFeatures : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        Func<GitHubApi?> create;
        if (context.ProviderRow<GitHubAccountRow>() is not null)
        {
            create = () => context.Services.GetService<IHttpClientFactory>() is { } http
                ? GitHubApi.ForDelegated(context, http.CreateClient(GitHubExtensions.ApiClientName)) : null;
        }
        else if (context.ProviderRow<GitHubPatAccountRow>() is not null)
        {
            create = () => GitHubApi.ForCredential(context.Http);
        }
        else
        {
            return next();
        }

        GitHubApi? api = null;
        GitHubApi? GetApi() => api ??= create();

        context.Bind<GitHubApi>(GetApi);
        context.Bind<ITaskReadFeature>(() => GetApi() is { } client
            ? new GitHubTaskReader(client, context.Host.Alias, context.Access.Contains(GitHubAccountProvider.PrivateRepositoriesAccessId))
            : null);
        return next();
    }
}
