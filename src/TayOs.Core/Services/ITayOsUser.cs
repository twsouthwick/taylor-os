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
}

public sealed record ConnectedAccountSummary(string Alias, string Provider, string DisplayName,
    bool CleanupEnabled, ConnectedAccountCapabilities Capabilities);

public interface IUserFeeds : IFeedSourceResolver;

/// <summary>Registers factories that are evaluated at most once per user, only when the feature is read.</summary>
public interface ITayOsUserBuilder
{
    Guid Id { get; }
    void AddFeature<TFeature>(Func<TFeature> create) where TFeature : class;
}

public interface IUserFeatureContributor
{
    void Contribute(ITayOsUserBuilder user);
}

public static class TayOsUserExtensions
{
    extension(ITayOsUser user)
    {
        public IUserAccounts Accounts => user.Features.GetRequiredFeature<IUserAccounts>();
        public IUserFeeds Feeds => user.Features.GetRequiredFeature<IUserFeeds>();
    }
}
