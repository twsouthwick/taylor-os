using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class DatabaseRetention(
    IDbContextFactory<TayOsDbContext> contexts, TimeProvider time, ILogger<DatabaseRetention> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan JobHistoryLifetime = TimeSpan.FromDays(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await PruneAsync(stoppingToken);
            }
            catch (Exception exception) when (TransientDatabaseFailure.IsTransient(exception) && !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not prune expired dashboard data. Retention will retry on its next run.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task PruneAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var jobCutoff = now - JobHistoryLifetime;
        await using var db = await contexts.CreateDbContextAsync(ct);
        // System-wide retention deletes only by expiry; it never exposes or materializes anyone's data.
        await db.PreparedMailboxOperations.IgnoreQueryFilters()
            .Where(o => o.ExpiresAtUtc <= now).ExecuteDeleteAsync(ct);
        await db.Jobs.IgnoreQueryFilters()
            .Where(j => j.CompletedAt <= jobCutoff && j.Status != WorkItemStatus.Queued && j.Status != WorkItemStatus.Running)
            .ExecuteDeleteAsync(ct);
    }
}
