using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

internal sealed class JobRunnerOptions
{
    public int MaxConcurrency { get; set; } = 1;
    public int MaxAttempts { get; set; } = 3;
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);
}

internal interface IJobQueue
{
    Task<JobSnapshot> EnqueueAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct);
    Task<IReadOnlyList<JobSnapshot>> ListAsync(CancellationToken ct);
    Task<IReadOnlyList<T>> ListAsync<T>(Func<JobSnapshot, T> project, CancellationToken ct);
    Task<IReadOnlyList<JobSourceStatus>> ReadLatestTerminalStatusesAsync(JobKind kind, CancellationToken ct);

    /// <summary>The owner's newest job of <paramref name="kind"/>, or its newest one with <paramref name="status"/>.</summary>
    Task<JobSnapshot?> ReadLatestAsync(JobKind kind, WorkItemStatus? status, CancellationToken ct);
    Task<JobSnapshot?> GetAsync(Guid id, CancellationToken ct);
    Task<JobSnapshot?> RetryAsync(Guid id, CancellationToken ct);
    Task<bool> CancelAsync(Guid id, CancellationToken ct);
    JobResult? ReadResult(JobSnapshot job);
    bool TryReadResult(JobSnapshot job, out JobResult? result);
}

/// <summary>
/// One user's durable job queue, created for the user by <see cref="UserJobsLink"/>. This file admits work: under the owner lock, enqueue and retry check the request
/// (<see cref="JobAdmission"/> for rules that need no data), coalesce it with active work, and record an idempotency key
/// or request alias so a replayed request returns the same job. <see cref="JobSystemStore"/> owns claims,
/// lease operations and cross-owner scheduling reads.
/// </summary>
internal sealed partial class JobQueue(
    ITayOsUser user,
    JobSignals signals,
    ProtectedJobData cache,
    IOwnerChangePublisher changes,
    IEnumerable<JobRegistration>? registrations = null,
    Func<IEnumerable<IJobAdmissionPolicy>>? admissionPolicies = null) : IJobQueue
{
    private IUserData contexts => user.Data;

    // Kinds without a registration are admitted with the defaults: the connection's lane and no coalescing.
    private readonly IReadOnlyDictionary<JobKind, JobRegistration> _registrations =
        (registrations ?? []).GroupBy(registration => registration.Kind).ToDictionary(group => group.Key, group => group.First());
    // Policies come from the user's scope when admission first needs them, so opening a user doesn't build them.
    private readonly Lazy<IReadOnlyDictionary<JobKind, IJobAdmissionPolicy>> _admissionPolicies = new(() =>
        (admissionPolicies?.Invoke() ?? []).ToDictionary(policy => policy.Kind));

    private JobRegistration? Registration(JobKind kind) => _registrations.GetValueOrDefault(kind);

    private JobCoalescing Coalescing(JobKind kind) => Registration(kind)?.Coalescing ?? JobCoalescing.None;
    public JobResult? ReadResult(JobSnapshot job) => cache.ReadResult(RequireOwnedResult(job));

    public bool TryReadResult(JobSnapshot job, out JobResult? result) => cache.TryReadResult(RequireOwnedResult(job), out result);

    private JobSnapshot RequireOwnedResult(JobSnapshot job) => job.OwnerId == user.Id
        ? job : throw new UnauthorizedAccessException("The job does not belong to this user.");

    public Task<IReadOnlyList<JobSnapshot>> ListAsync(CancellationToken ct) => ListAsync(static job => job, ct);

    public async Task<IReadOnlyList<T>> ListAsync<T>(Func<JobSnapshot, T> project, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var jobs = db.Jobs.AsNoTracking();
        var active = jobs.Where(j => j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running);
        var recentIds = jobs.Where(j => j.Status != WorkItemStatus.Queued && j.Status != WorkItemStatus.Running)
            .OrderByDescending(j => j.UpdatedAt).Take(50).Select(j => j.Id);
        // Use set membership in the same read so a job that changes status cannot be listed twice.
        var rows = jobs.Where(j => j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running || recentIds.Contains(j.Id))
            .OrderBy(j => j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running ? 0 : 1)
            .ThenBy(j => j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running ? j.Sequence : 0)
            .ThenByDescending(j => j.UpdatedAt)
            .Select(j => new JobSnapshot
            {
                Id = j.Id, ExecutionId = j.ExecutionId, OwnerId = j.OwnerId, ConnectionAlias = j.ConnectionAlias,
                Kind = j.Kind, Payload = j.Payload, Status = j.Status, Attempts = j.Attempts, ReplaySafe = j.ReplaySafe,
                Progress = j.Progress, Checkpoint = j.Checkpoint, Message = j.Message, Result = j.Result, Error = j.Error,
                UpdatedAt = j.UpdatedAt, LeaseToken = j.LeaseToken, CancelRequested = j.CancelRequested
            });

        var result = new List<T>(await active.Select(j => j.Id).Concat(recentIds).CountAsync(ct));
        await foreach (var job in rows.AsAsyncEnumerable().WithCancellation(ct))
            result.Add(project(job));
        return result;
    }

    public async Task<IReadOnlyList<JobSourceStatus>> ReadLatestTerminalStatusesAsync(JobKind kind, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var terminal = db.Jobs.AsNoTracking().Where(job => job.Kind == kind
            && job.Status != WorkItemStatus.Queued && job.Status != WorkItemStatus.Running);
        var latest = terminal.GroupBy(job => job.ConnectionAlias).Select(source => source.Max(job => job.Sequence));
        return await terminal.Where(job => latest.Contains(job.Sequence))
            .Select(job => new JobSourceStatus(job.ConnectionAlias, job.Status)).ToArrayAsync(ct);
    }

    public async Task<JobSnapshot?> ReadLatestAsync(JobKind kind, WorkItemStatus? status, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var jobs = db.Jobs.AsNoTracking().Where(job => job.Kind == kind);
        if (status is { } required)
            jobs = jobs.Where(job => job.Status == required);
        return (await jobs.OrderByDescending(job => job.Sequence).FirstOrDefaultAsync(ct))?.ToSnapshot();
    }

    public async Task<JobSnapshot?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return (await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct))?.ToSnapshot();
    }

    public async Task<JobSnapshot> EnqueueAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct) =>
        (await EnqueueCoreAsync(request, replaySafe, ct)).ToSnapshot();

    private async Task<Job> EnqueueCoreAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct)
    {
        // Assign queue sequence numbers in commit order for each owner.
        await using var locked = await LockedJobContext.OpenAsync(contexts, ct);
        var db = locked.Db;
        var ownerId = locked.OwnerId;

        var registration = Registration(request.Kind);
        var policy = _admissionPolicies.Value.GetValueOrDefault(request.Kind);
        if (policy is not null)
        {
            replaySafe = (registration ?? throw new InvalidOperationException($"No handler is registered for {request.Kind}.")).ReplaySafe;
        }
        var admission = policy is null ? new JobAdmissionDecision(request.ConnectionAlias)
            : await policy.AdmitAsync(user, request, db, ct);
        var alias = admission.ConnectionAlias;
        var key = registration?.IdempotencyKey?.Invoke(request) ?? JobAdmission.RequestKey(request.Id);

        if (request.Input is { } input && registration?.RequestInputType?.IsInstanceOfType(input) != true)
        {
            throw new InvalidOperationException("This kind of job doesn't take that request.");
        }
        if (policy is null && request.MessageId is not null)
        {
            throw new InvalidOperationException("Select a message from this owner's synced Inbox to summarize.");
        }

        JobAdmission.RequireConnectionRules(request, alias, registration);

        if (alias is not null && !await db.Set<AccountConnection>().AnyAsync(a => a.Alias == alias, ct))
        {
            throw new InvalidOperationException("The selected connection does not belong to this owner.");
        }

        if (request.Thread && request.MessageId is null)
        {
            throw new InvalidOperationException("Select a message to summarize its thread.");
        }

        var payload = admission.Payload ?? registration?.CreatePayload(request);

        var existing = await db.Jobs.SingleOrDefaultAsync(j => j.IdempotencyKey == key, ct);
        if (existing is not null)
        {
            if (existing.Kind != request.Kind || existing.ConnectionAlias != alias)
            {
                throw new InvalidOperationException("The request ID already belongs to a different job.");
            }
            if (policy is not null) await policy.ValidateExistingAsync(request, existing.ToState(), db, ct);
            return existing;
        }

        if (await FindAliasedJobAsync(db, key, ct) is { } aliased)
        {
            if (aliased.Kind != request.Kind || aliased.ConnectionAlias != alias)
            {
                throw new InvalidOperationException("The request ID already belongs to a different job.");
            }

            if (policy is not null) await policy.ValidateExistingAsync(request, aliased.ToState(), db, ct);
            return aliased;
        }

        if (await ActiveJobAsync(db, request.Kind, Coalescing(request.Kind), alias, request.ScheduledDueBeforeUtc, ct) is { } active)
        {
            return await AcknowledgeAsAsync(locked, key, active, ct);
        }

        var job = NewJob(request.Kind, Lane(request.Kind, alias), alias, key, replaySafe,
            payload ?? JsonSerializer.Serialize(new DashboardJobPayload(request.Source, request.Title, request.Description,
                request.MessageId, request.Thread)),
            await db.JobOperations.ReadTimeAsync(db, ct), ownerId,
            protectedInput: admission.ProtectedInput);
        if (policy is not null)
        {
            await policy.OnQueuedAsync(request, job.Id, db, ct);
        }
        if (admission.InitialResult is { } result)
        {
            job.Result = cache.SealResult(ownerId, job.ExecutionId, JsonSerializer.Serialize(result));
        }
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        signals.Worker.Pulse();
        changes.Publish(ownerId, ChangeTopic.Jobs);
        return job;
    }

    private string Lane(JobKind kind, string? alias) => Registration(kind)?.LaneFor(alias) ?? alias ?? "";

    // The job a request is acknowledged as instead of queueing another, by the kind's registered coalescing.
    private static Task<Job?> ActiveJobAsync(TayOsDbContextBase db, JobKind kind, JobCoalescing coalescing, string? alias,
        DateTimeOffset? dueBeforeUtc, CancellationToken ct)
    {
        var active = db.Jobs.Where(j => j.Kind == kind && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running));
        return coalescing switch
        {
            JobCoalescing.SameKind => active.OrderByDescending(j => j.Sequence).FirstOrDefaultAsync(ct),
            JobCoalescing.SameKindAndConnection => active.Where(j => j.ConnectionAlias == alias).OrderBy(j => j.Sequence).FirstOrDefaultAsync(ct),
            JobCoalescing.SameKindOrFinishedSinceDue => CoalescingJobs(db.Jobs, kind, dueBeforeUtc)
                .OrderByDescending(job => job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running)
                .ThenByDescending(job => job.Sequence).FirstOrDefaultAsync(ct),
            _ => Task.FromResult<Job?>(null)
        };
    }

    public async Task<JobSnapshot?> RetryAsync(Guid id, CancellationToken ct)
    {
        await using var locked = await LockedJobContext.OpenAsync(contexts, ct);
        var db = locked.Db;

        var original = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id && j.ReplaySafe
            && (j.Status == WorkItemStatus.Failed || j.Status == WorkItemStatus.Reconnect), ct);
        if (original is null)
        {
            return null;
        }

        var key = JobAdmission.RetryKey(id);
        var existing = await db.Jobs.SingleOrDefaultAsync(j => j.IdempotencyKey == key, ct)
            ?? await FindAliasedJobAsync(db, key, ct);
        if (existing is not null)
        {
            return existing.ToSnapshot();
        }

        if (_admissionPolicies.Value.GetValueOrDefault(original.Kind) is IJobRetryPolicy retryPolicy
            && !await retryPolicy.CanRetryAsync(original.Id, db, ct))
        {
            return null;
        }

        // As in EnqueueAsync, retrying an owner-wide refresh or digest while one is active is acknowledged as that job.
        var coalescing = Coalescing(original.Kind);
        if (coalescing is JobCoalescing.SameKindOrFinishedSinceDue or JobCoalescing.SameKind
            && await ActiveJobAsync(db, original.Kind, coalescing, original.ConnectionAlias, null, ct) is { } active)
        {
            return (await AcknowledgeAsAsync(locked, key, active, ct)).ToSnapshot();
        }

        var job = NewJob(original.Kind, Lane(original.Kind, original.ConnectionAlias), original.ConnectionAlias, key, original.ReplaySafe,
            original.Payload, await db.JobOperations.ReadTimeAsync(db, ct), locked.OwnerId,
            previousAttempt: original);
        job.Checkpoint = original.Checkpoint;
        job.Progress = original.Progress;
        job.Result = original.Result;
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        signals.Worker.Pulse();
        changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        return job.ToSnapshot();
    }

    private Job NewJob(JobKind kind, string lane, string? alias, string key, bool replaySafe, string payload, DateTimeOffset now,
        Guid ownerId, string? protectedInput = null, Job? previousAttempt = null)
    {
        var id = Guid.NewGuid();
        var executionId = previousAttempt?.ExecutionId ?? id;
        return new Job
        {
            Id = id, ExecutionId = executionId, Kind = kind, ConnectionAlias = alias,
            Lane = lane,
            IdempotencyKey = key, ReplaySafe = replaySafe, Payload = payload,
            ProtectedInput = protectedInput is null ? previousAttempt?.ProtectedInput : cache.ForInput(ownerId, executionId).Protect(protectedInput),
            CreatedAt = now, UpdatedAt = now, AvailableAt = now
        };
    }

    /// <summary>Active jobs of <paramref name="kind"/>, and those that finished after a scheduled request was due.</summary>
    internal static IQueryable<Job> CoalescingJobs(IQueryable<Job> jobs, JobKind kind, DateTimeOffset? dueBeforeUtc) =>
        jobs.Where(job => job.Kind == kind
            && (job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running
                || (dueBeforeUtc != null && job.UpdatedAt > dueBeforeUtc)));

    private static Task<Job?> FindAliasedJobAsync(TayOsDbContextBase db, string key, CancellationToken ct)
    {
        var jobs = db.Jobs;
        var aliases = db.JobRequestAliases;
        return jobs.SingleOrDefaultAsync(job => aliases.Any(alias => alias.IdempotencyKey == key && alias.JobId == job.Id), ct);
    }

    // Records that this request was acknowledged with an existing job, so replaying it returns the same job.
    private static async Task<Job> AcknowledgeAsAsync(LockedJobContext locked, string key, Job job, CancellationToken ct)
    {
        locked.Db.JobRequestAliases.Add(new JobRequestAlias { IdempotencyKey = key, JobId = job.Id });
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return job;
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = user.Id;
        var updated = await db.JobOperations.CancelAsync(db, ownerId, id, ct);
        if (updated)
        {
            signals.Worker.Pulse();
            changes.Publish(ownerId, ChangeTopic.Jobs);
        }

        return updated;
    }
}
