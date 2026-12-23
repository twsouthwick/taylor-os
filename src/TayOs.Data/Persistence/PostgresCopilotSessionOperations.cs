using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

internal sealed class PostgresCopilotSessionOperations : ICopilotSessionDatabaseOperations
{
    internal static PostgresCopilotSessionOperations Instance { get; } = new();

    public async Task<bool> LockRunningAsync(TayOsDbContextBase db, Guid ownerId, Guid sessionId, CancellationToken ct)
    {
        var running = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM ai.copilot_sessions
            WHERE "Id" = {sessionId} AND "OwnerId" = {ownerId} AND "Status" = 'Running'
            FOR UPDATE
            """).ToListAsync(ct);
        return running.Count != 0;
    }

    public Task EndAttemptAsync(TayOsDbContextBase db, Guid ownerId, Guid jobId, int attempt, string status, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            UPDATE ai.copilot_sessions SET "Status" = {status}, "EndedAtUtc" = clock_timestamp()
            WHERE "OwnerId" = {ownerId} AND "JobId" = {jobId} AND "Attempt" = {attempt} AND "Status" = 'Running'
            """, ct);
}
