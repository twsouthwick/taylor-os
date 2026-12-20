using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class DatabaseRetentionStore(IDbContextFactory<TayOsDbContext> contexts, TimeProvider time,
    IOptions<CopilotSessionOptions>? copilotSessions = null)
{
    private static readonly TimeSpan JobHistoryLifetime = TimeSpan.FromDays(30);

    internal async Task PruneAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var jobCutoff = now - JobHistoryLifetime;
        await using var db = await contexts.CreateDbContextAsync(ct);
        // System-wide retention expires rows and reconciles ended attempts without materializing any owner's data.
        await db.PreparedMailboxOperations.IgnoreQueryFilters()
            .Where(o => o.ExpiresAtUtc <= now).ExecuteDeleteAsync(ct);
        await db.CleanupPlans.IgnoreQueryFilters()
            .Where(p => p.CreatedAtUtc <= jobCutoff).ExecuteDeleteAsync(ct);
        await PruneSessionsAsync(db, now, copilotSessions?.Value.Retention ?? new CopilotSessionOptions().Retention, ct);
        // A connection's latest Reconnect job of a kind keeps account sync paused until the owner reconnects, which clears
        // it. Removing the connection deletes its jobs.
        var jobs = db.Jobs.IgnoreQueryFilters();
        await jobs
            .Where(j => j.CompletedAt <= jobCutoff && j.Status != WorkItemStatus.Queued && j.Status != WorkItemStatus.Running)
            .Where(j => j.Status != WorkItemStatus.Reconnect
                || jobs.Any(later => later.OwnerId == j.OwnerId && later.ConnectionAlias == j.ConnectionAlias && later.Kind == j.Kind
                    && later.Sequence > j.Sequence))
            .ExecuteDeleteAsync(ct);
    }

    // End sessions whose job attempt stopped running, then delete expired sessions and their events.
    private static async Task PruneSessionsAsync(TayOsDbContext db, DateTimeOffset now, TimeSpan retention, CancellationToken ct)
    {
        var stale = db.CopilotSessions.IgnoreQueryFilters().Where(s => s.Status == CopilotSessionStatus.Running
            && !db.Jobs.IgnoreQueryFilters().Any(j => j.Id == s.JobId && j.Status == WorkItemStatus.Running && j.Attempts == s.Attempt));
        await stale.Where(s => db.Jobs.IgnoreQueryFilters().Any(j => j.Id == s.JobId && j.Status == WorkItemStatus.Cancelled))
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, CopilotSessionStatus.Cancelled)
                .SetProperty(s => s.EndedAtUtc, now), ct);
        await stale.ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, CopilotSessionStatus.Failed)
            .SetProperty(s => s.EndedAtUtc, now), ct);

        var cutoff = now - retention;
        await db.CopilotSessions.IgnoreQueryFilters()
            .Where(s => s.Status != CopilotSessionStatus.Running && s.EndedAtUtc <= cutoff).ExecuteDeleteAsync(ct);
    }
}
