using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class DatabaseRetentionStore(IDbContextFactory<TayOsDbContext> contexts, TimeProvider time,
    IJobLifecycleStore jobLifecycle)
{
    private static readonly TimeSpan JobHistoryLifetime = TimeSpan.FromDays(30);

    internal async Task PruneAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var jobCutoff = now - JobHistoryLifetime;
        await using var db = await contexts.CreateDbContextAsync(ct);
        // System-wide retention expires rows without materializing any owner's data.
        await jobLifecycle.PruneAsync(db, jobCutoff, ct);
    }
}
