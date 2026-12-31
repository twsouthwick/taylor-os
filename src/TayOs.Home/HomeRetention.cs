using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Home;

/// <summary>
/// Deletes saved readings from an account that no longer resolves or that were read before its maximum cache age. The
/// selected entities stay, so the next refresh reads them again.
/// </summary>
internal sealed class HomeRetention(IOwnerChangePublisher changes) : IAccountDataRetention
{
    public IQueryable<Guid> Owners(TayOsDbContextBase db) => db.Set<HomeStateRow>().IgnoreQueryFilters().Select(row => row.OwnerId);

    public async Task PurgeAsync(ITayOsUser user, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var purged = new List<string>();
        foreach (var alias in await db.Set<HomeStateRow>().Select(row => row.AccountAlias).Distinct().ToListAsync(ct))
        {
            if (await user.ReadCacheCutoffAsync(alias, now, ct) is not { } cutoff)
                continue;
            if (await db.Set<HomeStateRow>().Where(row => row.AccountAlias == alias && row.ReadAt < cutoff).ExecuteDeleteAsync(ct) > 0)
                purged.Add(alias);
        }
        await transaction.CommitAsync(ct);
        foreach (var alias in purged)
            changes.Publish(user.Id, HomeChangeTopics.Entities(alias));
    }
}
