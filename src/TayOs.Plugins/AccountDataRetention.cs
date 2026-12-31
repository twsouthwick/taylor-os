using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Removes a module's data read from connected accounts once its account no longer resolves, or once it's older than the
/// account's maximum cache age. Register with <c>AddAccountDataRetention</c>; the platform runs it for the owner after an
/// account is removed and for every owner in the hourly retention sweep.
/// </summary>
public interface IAccountDataRetention
{
    /// <summary>The owners that may hold the module's account data, queried on a system context.</summary>
    IQueryable<Guid> Owners(TayOsDbContextBase db);

    /// <summary>
    /// Removes <paramref name="user"/>'s data that <see cref="AccountDataRetentionExtensions.ReadCacheCutoffAsync"/> says to
    /// remove. Use the user's own data and changes.
    /// </summary>
    Task PurgeAsync(ITayOsUser user, DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// Told after the platform commits an owner's account removal, outside its transaction. A failure doesn't undo the
/// removal, so an observer must not be the only path that removes data. Register with <c>TryAddEnumerable</c>.
/// </summary>
public interface IAccountDisconnectObserver
{
    Task OnDisconnectedAsync(ITayOsUser user, string alias, CancellationToken ct);
}

public static class AccountDataRetentionExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds <typeparamref name="TRetention"/> to the account data purged after a disconnect and by the hourly sweep. Adding
        /// it again has no effect.
        /// </summary>
        public ITayOsBuilder AddAccountDataRetention<TRetention>() where TRetention : class, IAccountDataRetention
        {
            var services = tayOs.Builder.Services;
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccountDataRetention, TRetention>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccountDisconnectObserver, AccountDataPurge>());
            services.TryAddSingleton(TimeProvider.System);
            return tayOs.AddRetentionPolicy<AccountDataRetentionSweep>();
        }
    }

    extension(ITayOsUser user)
    {
        /// <summary>
        /// Data from <paramref name="alias"/> read before the returned time must be removed: <see cref="DateTimeOffset.MaxValue"/>
        /// when the account no longer resolves, <paramref name="now"/> less its maximum cache age, or null to keep it.
        /// </summary>
        public async Task<DateTimeOffset?> ReadCacheCutoffAsync(string alias, DateTimeOffset now, CancellationToken ct) =>
            await user.ReadAccountAsync(alias, ct) is not { } account ? DateTimeOffset.MaxValue
                : account.DataUse.MaxCacheAge is { } age ? now - age
                : null;
    }
}

/// <summary>Purges the removed account's data right after the removal commits. The hourly sweep retries any failure.</summary>
internal sealed class AccountDataPurge(IEnumerable<IAccountDataRetention> retentions, TimeProvider time, ILogger<AccountDataPurge> logger)
    : IAccountDisconnectObserver
{
    public async Task OnDisconnectedAsync(ITayOsUser user, string alias, CancellationToken ct)
    {
        foreach (var retention in retentions)
        {
            try
            {
                await retention.PurgeAsync(user, time.GetUtcNow(), ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Could not purge a removed account's data with {Retention} ({FailureType}). The retention sweep will.",
                    retention.GetType().Name, exception.GetType().Name);
            }
        }
    }
}

/// <summary>Runs every account data retention for each owner that may hold its data, about once an hour.</summary>
internal sealed class AccountDataRetentionSweep(IEnumerable<IAccountDataRetention> retentions, ISystemDbContextFactory contexts,
    IOwnerScopeFactory scopes, ILogger<AccountDataRetentionSweep> logger) : IRetentionPolicy
{
    public async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        foreach (var retention in retentions)
        {
            List<Guid> owners;
            await using (var db = await contexts.CreateDbContextAsync(ct))
                owners = await retention.Owners(db).Distinct().ToListAsync(ct);
            foreach (var owner in owners)
            {
                try
                {
                    await using var user = await scopes.OpenUserAsync(owner, ct);
                    await retention.PurgeAsync(user, now, ct);
                }
                catch (Exception exception) when (!ct.IsCancellationRequested)
                {
                    // One owner's failure doesn't stop the others; the next sweep retries it.
                    logger.LogWarning("Could not purge an owner's account data with {Retention} ({FailureType}).",
                        retention.GetType().Name, exception.GetType().Name);
                }
            }
        }
    }
}
