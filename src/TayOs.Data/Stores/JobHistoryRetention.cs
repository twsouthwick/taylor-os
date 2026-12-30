using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>Deletes every owner's terminal job history once it's 30 days old.</summary>
internal sealed class JobHistoryRetention(IDbContextFactory<TayOsDbContext> contexts, IJobLifecycleStore jobLifecycle)
    : IRetentionPolicy
{
    private static readonly TimeSpan JobHistoryLifetime = TimeSpan.FromDays(30);

    public async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // System-wide retention expires rows without materializing any owner's data.
        await jobLifecycle.PruneAsync(db, now - JobHistoryLifetime, ct);
    }
}
