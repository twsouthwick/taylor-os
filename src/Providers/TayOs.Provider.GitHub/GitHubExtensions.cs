using TayOs.Plugins;

namespace TayOs.Provider.GitHub;

public static class GitHubExtensions
{
    internal const string ApiClientName = "GitHubApi";

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds GitHub.com accounts connected through an OAuth app or with a classic personal access token. Both bind the
        /// same features. Taylor OS binds no write features, even when the owner grants the Private repositories area, which
        /// GitHub only offers with write access.
        /// </summary>
        public ITayOsBuilder AddGitHub()
        {
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == GitHubAccountProvider.ProviderId))
            {
                return tayOs;
            }

            const string provider = GitHubAccountProvider.ProviderId;
            const string pat = GitHubPatAccountProvider.ProviderId;
            return tayOs.AddDbModelPlugin<GitHubAccountModel>()
                .AddAccountProvider<GitHubAccountProvider, GitHubAccountRow>(GitHubAccountProvider.ProviderKind,
                    GitHubAccountProvider.ReadConfiguration, "GitHub activity and notifications.", [typeof(GitHubApi)])
                // Owners choose each area, so an opt-in area such as Private repositories isn't preselected.
                .AddCredentialAccountProvider<GitHubPatAccountProvider, GitHubPatAccountRow>(GitHubPatAccountProvider.ProviderKind,
                    GitHubPatAccountProvider.Fields, "GitHub activity and notifications with a classic personal access token.",
                    [typeof(GitHubApi)], requireExplicitAccessSelection: true)
                .AddAccountAccessArea(GitHubAccountProvider.Activity)
                // The Notifications module takes over this definition, with the same ID, once it exists.
                .AddAccountAccessArea(GitHubAccountProvider.Notifications)
                .AddAccountAccessArea(GitHubAccountProvider.PrivateRepositories)
                .AddAccountScopes(provider, GitHubAccountProvider.ActivityAccessId,
                    [GitHubAccountProvider.ActivityScope], typeof(GitHubApi))
                .AddAccountScopes(provider, NotificationsAccountAccess.ReadId,
                    [GitHubAccountProvider.NotificationsScope], typeof(GitHubApi))
                .AddAccountScopes(provider, GitHubAccountProvider.PrivateRepositoriesAccessId,
                    [GitHubAccountProvider.PrivateRepositoriesScope], includesWriteAccess: true, typeof(GitHubApi))
                .AddCredentialAccountAccess(pat, GitHubAccountProvider.ActivityAccessId, typeof(GitHubApi))
                .AddCredentialAccountAccess(pat, NotificationsAccountAccess.ReadId, typeof(GitHubApi))
                .AddCredentialAccountAccess(pat, GitHubAccountProvider.PrivateRepositoriesAccessId, includesWriteAccess: true,
                    typeof(GitHubApi))
                .AddFeatureProvider<IAccountFeatureContext, GitHubAccountFeatures>()
                .AddProviderHttpClient(ApiClientName);
        }
    }
}
