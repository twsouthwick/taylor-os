using TayOs.Plugins;
using TayOs.Tasks;

namespace TayOs.Provider.GitHub;

public static class GitHubExtensions
{
    internal const string ApiClientName = "GitHubApi";

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds GitHub.com accounts connected through an OAuth app. Taylor OS binds no write features, even when the owner
        /// grants the Private repositories area, which GitHub only offers with write access.
        /// </summary>
        public ITayOsBuilder AddGitHub()
        {
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == GitHubAccountProvider.ProviderId))
            {
                return tayOs;
            }

            const string provider = GitHubAccountProvider.ProviderId;
            return tayOs.AddDbModelPlugin<GitHubAccountModel>()
                .AddAccountProvider<GitHubAccountProvider, GitHubAccountRow>(GitHubAccountProvider.ProviderKind,
                    GitHubAccountProvider.ReadConfiguration, "GitHub activity, notifications, and tasks.",
                    [typeof(GitHubApi), typeof(ITaskReadFeature)])
                .AddAccountAccessArea(GitHubAccountProvider.Activity)
                // The Notifications module takes over this definition, with the same ID, once it exists.
                .AddAccountAccessArea(GitHubAccountProvider.Notifications)
                .AddAccountAccessArea(GitHubAccountProvider.PrivateRepositories)
                .AddAccountScopes(provider, GitHubAccountProvider.ActivityAccessId,
                    [GitHubAccountProvider.ActivityScope], typeof(GitHubApi))
                .AddAccountScopes(provider, NotificationsAccountAccess.ReadId,
                    [GitHubAccountProvider.NotificationsScope], typeof(GitHubApi))
                .AddAccountScopes(provider, TasksAccountAccess.ReadId,
                    [GitHubAccountProvider.ActivityScope], typeof(ITaskReadFeature))
                .AddAccountScopes(provider, GitHubAccountProvider.PrivateRepositoriesAccessId,
                    [GitHubAccountProvider.PrivateRepositoriesScope], includesWriteAccess: true, typeof(GitHubApi))
                .AddFeatureProvider<IAccountFeatureContext, GitHubAccountFeatures>()
                .AddProviderHttpClient(ApiClientName);
        }
    }
}
