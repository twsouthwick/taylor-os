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

/// <summary>
/// The setup a user is built with. Links registered with <c>AddFeatureProvider&lt;IUserFeatureContext, T&gt;</c> run
/// when the user's scope opens and change <c>Host.Features</c>.
/// </summary>
public interface IUserFeatureContext : IFeatureContext<ITayOsUser>;

/// <summary>
/// Rebuilds the scope's user through its feature chain once the user's <c>ChangeToken</c> has fired, so a long-lived
/// scope such as a circuit or a running job doesn't keep stale entries. The same user instance is updated in place.
/// </summary>
public interface ITayOsUserRefresh
{
    ValueTask RefreshAsync(CancellationToken ct);
}

public static class TayOsUserExtensions
{
    private static string FeedKey(Guid id) => id.ToString("N");

    extension(ITayOsUser user)
    {
        public IUserAccounts Accounts => user.Features.GetRequiredFeature<IUserAccounts>();

        /// <summary>The user's followed feeds and OPML lists, keyed by <see cref="IFeedSource.Id"/>.</summary>
        public IReadOnlyList<IFeedSource> Feeds => user.Features.GetAll<IFeedSource>();

        /// <summary>Returns the user's followed feed or OPML list, or null if they don't follow it.</summary>
        public IFeedSource? Feed(Guid id) => user.Features.GetKeyed<IFeedSource>(FeedKey(id));
    }

    extension(IFeatureCollection features)
    {
        /// <summary>Adds a followed source as a keyed entry, where <c>user.Feeds</c> and <c>user.Feed(id)</c> find it.</summary>
        public void AddFeed(IFeedSource source) => features.AddKeyed(FeedKey(source.Id), source);
    }
}
