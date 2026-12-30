using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Agents;

/// <summary>
/// Reads an owner's agent jobs from the job store, on the owner's own context, so no read crosses owners. Inputs and
/// results are decrypted only here; one that can't be read is returned as null.
/// </summary>
internal sealed class AgentRunRecordDbStore(IJobStateStore? jobStates = null) : IAgentRunRecordStore
{
    private IJobStateStore jobs => jobStates
        ?? throw new InvalidOperationException("Agents need IJobStateStore, which the host hasn't registered.");

    public async Task<IReadOnlyList<AgentRunRecord>> ListAsync(ITayOsUser user, IReadOnlyCollection<JobKind> kinds,
        long? beforeSequence, int limit, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var query = Owned(db, user).Where(job => kinds.Contains(job.Kind));
        if (beforeSequence is { } cursor)
        {
            query = query.Where(job => job.Sequence < cursor);
        }
        var rows = await WithoutResults(query.OrderByDescending(job => job.Sequence).Take(limit)).ToListAsync(ct);
        return [.. rows.Select(ToRecord)];
    }

    public async Task<AgentRunRecord?> FindAsync(ITayOsUser user, Guid id, IReadOnlyCollection<JobKind> kinds, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var job = await WithoutResults(Owned(db, user).Where(job => job.Id == id && kinds.Contains(job.Kind))).SingleOrDefaultAsync(ct);
        return job is null ? null : ToRecord(job);
    }

    public async Task<IReadOnlyList<Guid>> ListCompletedAsync(ITayOsUser user, JobKind kind, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await Owned(db, user).Where(job => job.Kind == kind && job.Status == WorkItemStatus.Completed)
            .OrderByDescending(job => job.CompletedAt).ThenByDescending(job => job.Sequence)
            .Select(job => job.Id).ToArrayAsync(ct);
    }

    public async Task<IReadOnlyList<AgentRunRecord>> ReadAsync(ITayOsUser user, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var rows = await WithoutResults(Owned(db, user).Where(job => ids.Contains(job.Id))).ToListAsync(ct);
        return [.. rows.Select(ToRecord)];
    }

    public async Task<string?> ReadResultAsync(ITayOsUser user, Guid id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var job = await Owned(db, user).SingleOrDefaultAsync(job => job.Id == id, ct);
        return job is not null && jobs.TryReadResult(job, out var result) && result is not null
            ? JsonSerializer.Serialize(result)
            : null;
    }

    private IQueryable<JobState> Owned(TayOsDbContextBase db, ITayOsUser user)
    {
        var owner = user.Id;
        return jobs.Query(db).Where(job => job.OwnerId == owner);
    }

    // Records carry the protected input but not the dispatch payload or the saved result, which ReadResultAsync reads alone.
    private static IQueryable<JobState> WithoutResults(IQueryable<JobState> query) => query.Select(job => new JobState
    {
        Id = job.Id, OwnerId = job.OwnerId, ExecutionId = job.ExecutionId, Sequence = job.Sequence, Attempts = job.Attempts,
        Kind = job.Kind, ConnectionAlias = job.ConnectionAlias, Status = job.Status, ProtectedInput = job.ProtectedInput,
        Message = job.Message, Error = job.Error, CancelRequested = job.CancelRequested, CreatedAt = job.CreatedAt,
        StartedAt = job.StartedAt, UpdatedAt = job.UpdatedAt, CompletedAt = job.CompletedAt
    });

    private AgentRunRecord ToRecord(JobState job) => new(job.Id, job.Kind, job.Sequence, job.Status, job.Attempts, job.Message,
        job.CreatedAt, job.UpdatedAt)
    {
        ConnectionAlias = job.ConnectionAlias,
        Error = job.Error,
        CancelRequested = job.CancelRequested,
        StartedAt = job.StartedAt,
        CompletedAt = job.CompletedAt,
        InputJson = jobs.TryReadInput(job, out var input) ? input : null
    };
}
