using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Services;

internal static class TayOsUserFeatures
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Builds each user scope's, request's and circuit's <see cref="ITayOsUser"/> through the
        /// <see cref="IUserFeatureContext"/> chain when the scope binds its owner.
        /// </summary>
        public ITayOsBuilder AddUserFeatures()
        {
            builder.Builder.Services.AddTayOsUserHost();
            return builder.AddFeatureProvider<IUserFeatureContext, PlatformFeatures>();
        }
    }

    /// <summary>Adds the user's connected accounts and feed sources until they become keyed entries on the user.</summary>
    private sealed class PlatformFeatures : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
        {
            var features = context.Host.Features;
            if (context.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ConnectedAccountResolver)))
            {
                features.Set<IUserAccounts>(new UserAccounts(context.Services));
            }
            if (context.Services.GetService<IUserFeeds>() is { } feeds)
            {
                features.Set(feeds);
            }
            return ValueTask.CompletedTask;
        }
    }

    // Hosts can open user scopes without account OAuth settings, so the resolver is created on first use, not when the user is built.
    private sealed class UserAccounts(IServiceProvider services) : IUserAccounts
    {
        private ConnectedAccountResolver Accounts => field ??= services.GetRequiredService<ConnectedAccountResolver>();

        public Task<IReadOnlyList<ConnectedAccountSummary>> ListAsync(CancellationToken ct) => Accounts.ListAsync(ct);

        public Task<IConnectedAccount?> GetAsync(string alias, CancellationToken ct) => Accounts.GetAsync(alias, ct);

        public Task<(IConnectedAccount? Account, bool ProviderUnavailable)> ResolveAsync(string alias, CancellationToken ct) =>
            Accounts.ResolveAsync(alias, ct);
    }
}
