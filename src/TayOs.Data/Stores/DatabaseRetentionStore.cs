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
        // System-wide retention deletes only by expiry; it never exposes or materializes anyone's data.
        await db.PreparedMailboxOperations.IgnoreQueryFilters()
            .Where(o => o.ExpiresAtUtc <= now).ExecuteDeleteAsync(ct);
        await db.CleanupPlans.IgnoreQueryFilters()
            .Where(p => p.CreatedAtUtc <= jobCutoff).ExecuteDeleteAsync(ct);
        await CopilotSessionStore.PruneAsync(db, now, copilotSessions?.Value.Retention ?? new CopilotSessionOptions().Retention, ct);
        await db.Jobs.IgnoreQueryFilters()
            .Where(j => j.CompletedAt <= jobCutoff && j.Status != WorkItemStatus.Queued && j.Status != WorkItemStatus.Running)
            .ExecuteDeleteAsync(ct);
    }
}
