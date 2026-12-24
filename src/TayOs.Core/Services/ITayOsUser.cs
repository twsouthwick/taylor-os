using Microsoft.AspNetCore.Http.Features;
using TayOs.Accounts;
using TayOs.Feeds;

namespace TayOs.Services;

public interface ITayOsUser : IFeatureHost
{
    Guid Id { get; }
}

public interface IUserAccounts
{
    Task<IReadOnlyList<ConnectedAccountSummary>> ListAsync(CancellationToken ct);
    Task<IConnectedAccount?> GetAsync(string alias, CancellationToken ct);

    /// <summary>Resolves an account and identifies a readable grant whose provider is no longer configured.</summary>
    async Task<(IConnectedAccount? Account, bool ProviderUnavailable)> ResolveAsync(string alias, CancellationToken ct) =>
        (await GetAsync(alias, ct), false);
}

public sealed record ConnectedAccountSummary(string Alias, string Provider, string DisplayName,
    ConnectedAccountAccess Access);

public interface IUserFeeds : IFeedSourceResolver;

/// <summary>
/// The setup a user is built with. Links registered with <c>AddFeatureProvider&lt;IUserFeatureContext, T&gt;</c> run
/// when the user's scope opens and change <c>Host.Features</c>.
/// </summary>
public interface IUserFeatureContext : IFeatureContext<ITayOsUser>;

public static class TayOsUserExtensions
{
    extension(ITayOsUser user)
    {
        public IUserAccounts Accounts => user.Features.GetRequiredFeature<IUserAccounts>();
        public IUserFeeds Feeds => user.Features.GetRequiredFeature<IUserFeeds>();
    }
}
