using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Services;

internal sealed class EfConnectedAccountState(IEnumerable<ProviderAccountStateQuery> providers) : IConnectedAccountState
{
    public IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db)
    {
        var accounts = providers.Select(provider => provider.RequiredProviderOptIn is { } id
            ? provider.Query(db).Where(account => db.Set<ProviderOptIn>()
                .Any(choice => choice.OwnerId == account.OwnerId && choice.ProviderId == id))
            : provider.Query(db)).Aggregate(
            (IQueryable<ConnectedAccountState>?)null, (all, provider) => all?.Concat(provider) ?? provider)
            ?? db.Set<AccountConnection>().Where(_ => false).Select(account => new ConnectedAccountState
        {
            OwnerId = account.OwnerId,
            Alias = account.Alias,
            DisplayName = account.DisplayName!,
            Provider = account.Provider,
            Revision = Guid.Empty,
            CacheGeneration = 0,
            Access = ConnectedAccountAccess.None
        });
        // IgnoreQueryFilters affects the entire composed query, so apply it only for system contexts.
        return db.CurrentOwnerId is null ? accounts.IgnoreQueryFilters() : accounts;
    }

    public Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        ConnectedAccountCacheGeneration.BumpAsync(db, alias, ct);
}

internal static class ConnectedAccountStateRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddConnectedAccountState()
        {
            builder.Builder.Services.TryAddSingleton<IConnectedAccountState, EfConnectedAccountState>();
            return builder;
        }
    }
}
