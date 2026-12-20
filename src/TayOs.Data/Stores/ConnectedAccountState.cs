using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Services;

internal sealed class PostgresConnectedAccountState : IConnectedAccountState
{
    public IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db) =>
        db.Set<ConnectedAccount>().AsNoTracking().Select(account => new ConnectedAccountState
        {
            Alias = account.ConnectionId,
            DisplayName = account.Mailbox.DisplayName!,
            Revision = account.Revision,
            CacheGeneration = db.Set<ConnectionCacheGeneration>().Where(row => row.ConnectionId == account.ConnectionId)
                .Select(row => (long?)row.Generation).SingleOrDefault() ?? 0,
            Capabilities = account.Capabilities
        });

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
