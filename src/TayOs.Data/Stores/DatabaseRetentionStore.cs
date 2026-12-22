using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class DatabaseRetentionStore(IDbContextFactory<TayOsDbContext> contexts, TimeProvider time,
    IOptions<CopilotSessionOptions>? copilotSessions = null, IJobStateStore? jobStates = null,
    IJobLifecycleStore? jobLifecycle = null)
{
    private static readonly TimeSpan JobHistoryLifetime = TimeSpan.FromDays(30);

    internal async Task PruneAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var jobCutoff = now - JobHistoryLifetime;
        await using var db = await contexts.CreateDbContextAsync(ct);
        // System-wide retention expires rows and reconciles ended attempts without materializing any owner's data.
        await PruneSessionsAsync(db, now, copilotSessions?.Value.Retention ?? new CopilotSessionOptions().Retention, jobStates, ct);
        if (jobLifecycle is not null)
            await jobLifecycle.PruneAsync(db, jobCutoff, ct);
    }

    // End sessions whose job attempt stopped running, then delete expired sessions and their events.
    private static async Task PruneSessionsAsync(TayOsDbContext db, DateTimeOffset now, TimeSpan retention,
        IJobStateStore? jobStates, CancellationToken ct)
    {
        if (jobStates is not null)
        {
            var jobs = jobStates.Query(db);
            var stale = db.CopilotSessions.IgnoreQueryFilters().Where(s => s.Status == CopilotSessionStatus.Running
                && !jobs.Any(j => j.Id == s.JobId && j.Status == WorkItemStatus.Running && j.Attempts == s.Attempt));
            await stale.Where(s => jobs.Any(j => j.Id == s.JobId && j.Status == WorkItemStatus.Cancelled))
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, CopilotSessionStatus.Cancelled)
                    .SetProperty(s => s.EndedAtUtc, now), ct);
            await stale.ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, CopilotSessionStatus.Failed)
                .SetProperty(s => s.EndedAtUtc, now), ct);
        }

        var cutoff = now - retention;
        await db.CopilotSessions.IgnoreQueryFilters()
            .Where(s => s.Status != CopilotSessionStatus.Running && s.EndedAtUtc <= cutoff).ExecuteDeleteAsync(ct);
    }
}
