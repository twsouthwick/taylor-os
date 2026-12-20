using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Services;

internal sealed class PostgresConnectedAccountState : IConnectedAccountState
{
    public IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db)
    {
        // Modules compose this into their own queries. IgnoreQueryFilters and AsNoTracking apply to a whole query, so only a
        // system context ignores the owner filter, and the projection relies on not being an entity rather than AsNoTracking.
        var accounts = db.Set<ConnectedAccount>();
        return (db.CurrentOwnerId is null ? accounts.IgnoreQueryFilters() : accounts).Select(account => new ConnectedAccountState
        {
            OwnerId = account.OwnerId,
            Alias = account.ConnectionId,
            DisplayName = account.Mailbox.DisplayName!,
            Provider = account.Provider,
            Revision = account.Revision,
            CacheGeneration = db.Set<ConnectionCacheGeneration>()
                .Where(row => row.OwnerId == account.OwnerId && row.ConnectionId == account.ConnectionId)
                .Select(row => (long?)row.Generation).SingleOrDefault() ?? 0,
            Capabilities = account.Capabilities
        });
    }

    public Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        if (db.CurrentOwnerId is not { } owner || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required.");
        }
        return ConnectedAccountStore.BumpCacheGenerationAsync(db, owner, alias, ct);
    }
}

internal static class ConnectedAccountStateRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddConnectedAccountState()
        {
            builder.Builder.Services.TryAddSingleton<IConnectedAccountState, PostgresConnectedAccountState>();
            return builder;
        }
    }
}
